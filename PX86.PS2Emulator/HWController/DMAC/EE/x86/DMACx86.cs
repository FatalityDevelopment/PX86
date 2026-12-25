using PX86;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.EE;
using PX86.PS2Emulator.Memory;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.HWController
{
    // ============================================================================
    //  The EE DMAC, emitted: the channel registers' writes (CHCR start/stop, D_CTRL,
    //  D_STAT, D_PCR, D_ENABLEW), a start (the channel's block filled from its live
    //  registers, armed, its handler run), resume, completion (immediate, or a native
    //  event a delay later), cancel, the pending-start sweep, D_STAT/D_PCR into CPCOND0
    //  and the DMAC interrupt line, and the atomic-resume retry (a native event). Its
    //  state is DmacState, DmacRuntimeState and the register window; the managed Dmac
    //  reads the same memory.
    //
    //  Each channel's handler -- the device side of a transfer -- is HandlerTable[ch]:
    //  ECX the channel, EDX 0 a start / 1 a resume; EAX 1 when the transfer is complete
    //  (the DMAC then completes it). A device still in managed code is reached through
    //  its stub, which runs the device's handler (and its completion) there.
    //
    //  Entries (Win64, not leaves -- a handler may reach managed device code):
    //    WriteChcr(ch, value)  Queue(ch)  Resume(ch)  Complete(ch)  Finish(ch)
    //    MarkComplete(ch, delay)  ScheduleAtomicResume(ch)  Cancel(ch)  CheckInterrupt()
    //    WriteCtrl(v)  WriteStat(v)  WritePcr(v)  WriteEnable(v)  Advance()
    //    event kinds CompleteEventKind (sequence << 4 | ch), AtomicResumeEventKind (same)
    // ============================================================================
    internal static unsafe partial class DmacNative
    {
        internal const int CompleteEventKind = 2, AtomicResumeEventKind = 3;

        // DmaRequestNative.
        private const int RSequence = 0x00, RChannel = 0x08, RMadr = 0x0C, RQwc = 0x10, RChcr = 0x14, RTadr = 0x18,
            RSadr = 0x1C, RStarted = 0x20, RForceCompleteOnly = 0x24, RCompletionScheduled = 0x28,
            RHandlerExecuting = 0x34, RVifChainResume = 0x38, RVifChainMfifoResume = 0x3C,
            RVifChainSkipTte = 0x40, RVifChainTagAddr = 0x58, RSize = 0x60;
        // DmacRuntimeState.
        private const int NActive = 0x00, NMfifoDrain = 0x50, NEnable = 0x54, NPendingCount = 0xB0;
        private const int CHCR = 0x00, MADR = 0x10, QWC = 0x20, TADR = 0x30, ASR0 = 0x40, SADR = 0x80;
        private const int DCtrl = 0xE000, DStat = 0xE010, DPcr = 0xE020, DEnable = 0xF520;

        private static int S(string f) => (int)Marshal.OffsetOf<Dmac.DmacState>(f);
        private static readonly int SBlocks = S(nameof(Dmac.DmacState.Blocks));
        private static readonly int SActiveMask = S(nameof(Dmac.DmacState.ActiveMask));
        private static readonly int SPendingMask = S(nameof(Dmac.DmacState.PendingMask));
        private static readonly int SActivePumpMask = S(nameof(Dmac.DmacState.ActivePumpMask));
        private static readonly int SPendingStartMask = S(nameof(Dmac.DmacState.PendingStartMask));
        private static readonly int SStallControl = S(nameof(Dmac.DmacState.StallControl));
        private static readonly int SStallDrain = S(nameof(Dmac.DmacState.StallDrain));
        private static readonly int SNextSequence = S(nameof(Dmac.DmacState.NextSequence));
        private static readonly int SByteCredit = S(nameof(Dmac.DmacState.ByteCredit));
        private static readonly int SCompletionDelay = S(nameof(Dmac.DmacState.CompletionDelay));
        private static readonly int SScheduledCompletion = S(nameof(Dmac.DmacState.ScheduledCompletion));
        private static readonly int SDmaActive = S(nameof(Dmac.DmacState.DmaActive));
        private static readonly int STerminalResumeRetired = S(nameof(Dmac.DmacState.TerminalResumeRetired));
        private static readonly int SAtomicResumeScheduled = S(nameof(Dmac.DmacState.AtomicResumeScheduled));
        private static readonly int SGifDrainWait = S(nameof(Dmac.DmacState.GifDrainWait));

        // The channels' register offsets in the window, by channel.
        private static readonly int* BaseTable = InitBaseTable();
        private static int* InitBaseTable()
        {
            int* t = (int*)NativeMemory.Alloc(16, sizeof(int));
            int[] b = { 0x8000, 0x9000, 0xA000, 0xB000, 0xB400, 0xC000, 0xC400, 0xC800, 0xD000, 0xD400 };
            for (int i = 0; i < 10; i++) t[i] = b[i];
            return t;
        }

        // Each channel's handler (see above).
        internal static readonly long* HandlerTable = (long*)NativeMemory.AllocZeroed(16, 8);
        // The stub that runs a managed device's handler.
        internal static long ManagedHandlerStub;

        internal static delegate* unmanaged<int, uint, void> WriteChcr;
        internal static delegate* unmanaged<int, void> Queue;
        internal static delegate* unmanaged<int, void> Resume;
        internal static delegate* unmanaged<int, void> Complete;
        internal static delegate* unmanaged<int, void> Finish;
        internal static delegate* unmanaged<int, int, void> MarkComplete;
        internal static delegate* unmanaged<int, void> ScheduleAtomicResume;
        internal static delegate* unmanaged<int, void> Cancel;
        internal static delegate* unmanaged<void> CheckInterrupt;
        internal static delegate* unmanaged<uint, void> WriteCtrl;
        internal static delegate* unmanaged<uint, void> WriteStat;
        internal static delegate* unmanaged<uint, void> WritePcr;
        internal static delegate* unmanaged<uint, void> WriteEnable;
        internal static delegate* unmanaged<void> Advance;
        internal static delegate* unmanaged<ulong, void> CompleteEvent;
        internal static delegate* unmanaged<ulong, void> AtomicResumeEvent;
        // For emitted callers (each with its own frame).
        internal static long QueueEntry, ResumeEntry, CompleteEntry, ScheduleAtomicResumeEntry, CheckInterruptEntry,
            FinishEntry, MarkCompleteEntry, CancelEntry;

        private static bool built;

        // ---- managed device sides (until each device is native) ----
        [UnmanagedCallersOnly]
        private static void ManagedHandler(int channel, int resume) => Dmac.instance?.RunHandlerFromNative(channel, resume != 0);

        [UnmanagedCallersOnly]
        private static void ManagedVifChainCompletion(int channel) => Dmac.instance?.ResumeVifChainFromNative(channel);

        private sealed class Sub
        {
            public readonly List<int> Sites = new();
            public int Entry = -1;
            public void Call(X64Emitter x) => Sites.Add(x.CallRel32Placeholder());
            public void Jump(X64Emitter x) => Sites.Add(x.JmpRel32Placeholder());
            public void Place(X64Emitter x) => Entry = x.Position;
            public void Patch(X64Emitter x) { foreach (int s in Sites) x.PatchRel32(s, Entry); }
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

        // bt r32, r32 (CF = the bit).
        private static void Bt32(X64Emitter x, X64Reg rm, X64Reg bit)
        {
            int r = (int)bit, b = (int)rm;
            if (r >= 8 || b >= 8) x.U8((byte)(0x40 | (r >= 8 ? 4 : 0) | (b >= 8 ? 1 : 0)));
            x.U8(0x0F); x.U8(0xA3);
            x.U8((byte)(0xC0 | ((r & 7) << 3) | (b & 7)));
        }

        // bsf r32, r32.
        private static void Bsf32(X64Emitter x, X64Reg dst, X64Reg src)
        {
            int r = (int)dst, b = (int)src;
            if (r >= 8 || b >= 8) x.U8((byte)(0x40 | (r >= 8 ? 4 : 0) | (b >= 8 ? 1 : 0)));
            x.U8(0x0F); x.U8(0xBC);
            x.U8((byte)(0xC0 | ((r & 7) << 3) | (b & 7)));
        }

        // Registers inside: R15 DmacState, R14 the register window, R13 DmacRuntimeState
        // (callee-saved: kept by every routine). Internal routines take the channel in ECX
        // and keep it in EBX where they call on.
        internal static void Build()
        {
            if (built)
                return;
            built = true;
            IntcNative.Build();
            EventQueueNative.EnsureBuilt();

            var x = new X64Emitter();
            long hwRegs = SprKickX86.HwRegsAddress;

            var iCheck = new Sub();
            var iCompleteActive = new Sub();
            var iCompleteScheduled = new Sub();
            var iMark = new Sub();
            var iFinish = new Sub();
            var iComplete = new Sub();
            var iStart = new Sub();
            var iTryStart = new Sub();
            var iQueue = new Sub();
            var iResume = new Sub();
            var iAtomic = new Sub();
            var iAtomicEvent = new Sub();
            var iCancel = new Sub();
            var iWriteChcr = new Sub();
            var iNotify = new Sub();
            var iWriteCtrl = new Sub();
            var iWriteStat = new Sub();
            var iWritePcr = new Sub();
            var iWriteEnable = new Sub();
            var iAdvance = new Sub();
            var entries = new Dictionary<string, int>();

            // ---- public entries: the base registers, then the internal routine ----
            void Entry(string name, Sub target, Action<X64Emitter> args = null)
            {
                entries[name] = x.Position;
                x.Vzeroupper();
                x.Push(R13); x.Push(R14); x.Push(R15);
                x.SubRspImm32(32);                                    // 8 + 24 + 32: aligned
                x.MovReg64Imm64(R15, (long)Dmac.S);
                x.MovReg64Imm64(R14, hwRegs);
                x.MovReg64Imm64(R13, (long)Dmac.Native);
                args?.Invoke(x);
                target.Call(x);
                x.AddRspImm32(32);
                x.Pop(R15); x.Pop(R14); x.Pop(R13);
                x.Ret();
            }
            Entry("WriteChcr", iWriteChcr);
            Entry("Queue", iQueue);
            Entry("Resume", iResume);
            Entry("Complete", iComplete);
            Entry("Finish", iFinish);
            Entry("MarkComplete", iMark);
            Entry("ScheduleAtomicResume", iAtomic);
            Entry("Cancel", iCancel);
            Entry("CheckInterrupt", iCheck);
            Entry("CompleteEvent", iCompleteScheduled, e =>
            {
                e.MovReg64Reg64(RDX, RCX);
                e.Shr64Imm(RDX, 4);
                e.And32Imm(RCX, 0xF);
            });
            Entry("AtomicEvent", iAtomicEvent);
            Entry("WriteCtrl", iWriteCtrl);
            Entry("WriteStat", iWriteStat);
            Entry("WritePcr", iWritePcr);
            Entry("WriteEnable", iWriteEnable);
            Entry("Advance", iAdvance);

            // ---- the managed device stub: ECX channel, EDX resume ----
            int eStub = x.Position;
            x.SubRspImm32(40);
            x.MovReg64Imm64(RAX, (long)(delegate* unmanaged<int, int, void>)&ManagedHandler);
            x.CallReg(RAX);
            x.Xor32RegReg(RAX, RAX);
            x.AddRspImm32(40);
            x.Ret();

            // ================= CheckInterrupt =================
            iCheck.Place(x);
            {
                // CPCOND0: every channel either done or outside D_PCR's CPC set.
                x.Mov32(RAX, R14, DStat);
                x.Mov32(R8, R14, DPcr);
                x.Not32(R8);
                x.Or32RegReg(R8, RAX);
                x.And32Imm(R8, 0x3FF);
                x.Xor32RegReg(RCX, RCX);
                x.Cmp32Imm(R8, 0x3FF);
                int noCond = x.JnzRel32Placeholder();
                x.MovReg32Imm32(RCX, 1);
                Here(x, noCond);
                // The line: a masked channel, SIS/SIM, MEIS/MEIM or a bus error, the DMAC on.
                x.Xor32RegReg(RDX, RDX);
                var on = new List<int>();
                x.MovReg32Reg32(R8, RAX);
                x.Shr32Imm(R8, 16);
                x.And32RegReg(R8, RAX);
                x.Test32Imm(R8, 0x3FF); on.Add(x.JnzRel32Placeholder());
                x.MovReg32Reg32(R8, RAX);
                x.And32Imm(R8, (1 << 13) | (1 << 29));
                x.Cmp32Imm(R8, (1 << 13) | (1 << 29)); on.Add(x.JeRel32Placeholder());
                x.MovReg32Reg32(R8, RAX);
                x.And32Imm(R8, (1 << 14) | (1 << 30));
                x.Cmp32Imm(R8, (1 << 14) | (1 << 30)); on.Add(x.JeRel32Placeholder());
                x.Test32Imm(RAX, 0x8000); on.Add(x.JnzRel32Placeholder());
                int off = x.JmpRel32Placeholder();
                Here(x, on);
                var disabled = new List<int>();
                EmitDisabled(x, disabled);
                x.MovReg32Imm32(RDX, 1);
                Here(x, disabled);
                Here(x, off);
                x.MovReg64Imm64(RAX, IntcNative.DmacStateEntry);
                x.JmpReg(RAX);                                        // a leaf: tail call
            }

            // ================= CompleteActive(ch): CompleteChannel and the block back =================
            iCompleteActive.Place(x);
            {
                x.Push(RBX);
                x.SubRspImm32(32);
                x.MovReg32Reg32(RBX, RCX);
                EmitRegs(x, RBX, R9);
                x.Mov32(RAX, R9, CHCR);
                x.And32Imm(RAX, ~0x100);
                x.MovMem32(R9, CHCR, RAX);
                x.MovMem32Imm32(R9, QWC, 0);
                EmitBit(x, RBX, RAX);
                x.Or32MemReg(R14, DStat, RAX);
                iCheck.Call(x);
                // The channel at rest.
                EmitActiveClear(x, RBX);
                EmitFlag(x, RBX, SDmaActive, 0);
                EmitFlag(x, RBX, SAtomicResumeScheduled, 0);
                EmitBit(x, RBX, RAX);
                x.Not32(RAX);
                x.Mov32(RDX, R15, SActivePumpMask);
                x.And32RegReg(RDX, RAX);
                x.MovMem32(R15, SActivePumpMask, RDX);
                x.Xor32RegReg(R8, R8);
                x.MovMem64BaseIndexScale8Disp32(R15, RBX, SByteCredit, R8);
                EmitClearBlock(x, RBX);
                x.AddRspImm32(32);
                x.Pop(RBX);
                x.Ret();
            }

            // ================= CompleteScheduled(ch, RDX sequence) =================
            iCompleteScheduled.Place(x);
            {
                var ret = new List<int>();
                EmitActiveTest(x, RCX, ret);
                EmitBlock(x, RCX, R10);
                x.Cmp64(RDX, R10, RSequence); ret.Add(x.JnzRel32Placeholder());
                x.Push(RBX);
                x.SubRspImm32(32);
                x.MovReg32Reg32(RBX, RCX);
                iCompleteActive.Call(x);
                // STR clear and the interrupt are visible before a queued start runs: the sweep's.
                EmitPendingToStart(x, RBX);
                x.AddRspImm32(32);
                x.Pop(RBX);
                Here(x, ret);
                x.Ret();
            }

            // ================= MarkComplete(ch, EDX delay) =================
            iMark.Place(x);
            {
                var ret = new List<int>();
                EmitActiveTest(x, RCX, ret);
                EmitBlock(x, RCX, R10);
                x.CmpMem32Imm8(R10, RCompletionScheduled, 0); ret.Add(x.JnzRel32Placeholder());
                x.MovMem32Imm32(R10, RCompletionScheduled, 1);
                x.Cmp32Imm(RDX, 0);
                int later = x.JgRel32Placeholder();
                x.Mov64(RDX, R10, RSequence);
                iCompleteScheduled.Jump(x);
                Here(x, later);
                // The completion event, (sequence << 4 | channel), a delay later.
                x.Mov64(R8, R10, RSequence);
                x.Shl64Imm(R8, 4);
                x.Or64RegReg(R8, RCX);
                x.MovReg32Reg32(RCX, RDX);
                x.MovReg32Imm32(RDX, CompleteEventKind);
                x.MovReg64Imm64(RAX, EventQueueNative.PushEntry);
                x.JmpReg(RAX);
                Here(x, ret);
                x.Ret();
            }

            // ================= Finish(ch): FinishDMA =================
            iFinish.Place(x);
            {
                // The channel's completion delay where it completes later (never the IPU's).
                x.Xor32RegReg(RDX, RDX);
                x.Cmp32Imm(RCX, 3);
                int now = x.JeRel32Placeholder();
                x.Cmp32Imm(RCX, 4);
                int now2 = x.JeRel32Placeholder();
                x.Movzx32FromMem8BaseIndexDisp(RAX, R15, RCX, SScheduledCompletion);
                x.Test32RegReg(RAX, RAX);
                int now3 = x.JzRel32Placeholder();
                x.Mov32BaseIndexScale4Disp32(RDX, R15, RCX, SCompletionDelay);
                x.Cmp32Imm(RDX, 0);
                int pos = x.JgRel32Placeholder();
                x.Xor32RegReg(RDX, RDX);
                Here(x, pos, now, now2, now3);
                iMark.Jump(x);
            }

            // ================= Complete(ch): CompleteDMA =================
            iComplete.Place(x);
            {
                var finish = new List<int>();
                EmitActiveTest(x, RCX, finish);                       // no request: Finish's no-op
                EmitBlock(x, RCX, R10);
                x.CmpMem32Imm8(R10, RHandlerExecuting, 0);
                int executing = x.JnzRel32Placeholder();
                x.Cmp32Imm(RCX, 1); finish.Add(x.JaRel32Placeholder());
                x.CmpMem32Imm8(R10, RVifChainResume, 0); finish.Add(x.JzRel32Placeholder());
                // A VIF chain that resumes from its completion: the VIF's.
                x.SubRspImm32(40);
                x.MovReg64Imm64(RAX, (long)(delegate* unmanaged<int, void>)&ManagedVifChainCompletion);
                x.CallReg(RAX);
                x.AddRspImm32(40);
                x.Ret();
                Here(x, finish);
                iFinish.Jump(x);
                Here(x, executing);
                x.Ret();
            }

            // ================= Start(ch): StartRequest =================
            iStart.Place(x);
            {
                x.Push(RBX);
                x.SubRspImm32(32);
                x.MovReg32Reg32(RBX, RCX);
                EmitRegs(x, RBX, R9);
                EmitBlock(x, RBX, R10);
                // The live registers, not the queued snapshot.
                foreach ((int reg, int field) in new[] { (CHCR, RChcr), (MADR, RMadr), (QWC, RQwc), (SADR, RSadr), (TADR, RTadr) })
                {
                    x.Mov32(RAX, R9, reg);
                    x.MovMem32(R10, field, RAX);
                }
                var done = new List<int>();
                x.Mov32(RAX, R9, CHCR);
                x.Test32Imm(RAX, 0x100);
                int started = x.JnzRel32Placeholder();
                // Stopped before it ran: the block goes back.
                EmitActiveClear(x, RBX);
                EmitClearBlock(x, RBX);
                EmitPendingToStart(x, RBX);
                done.Add(x.JmpRel32Placeholder());
                Here(x, started);
                x.MovMem32Imm32(R10, RStarted, 1);
                EmitFlag(x, RBX, SDmaActive, 1);
                EmitFlag(x, RBX, STerminalResumeRetired, 0);
                x.CmpMem32Imm8(R10, RForceCompleteOnly, 0);
                int run = x.JzRel32Placeholder();
                x.MovReg32Reg32(RCX, RBX);
                x.Xor32RegReg(RDX, RDX);
                iMark.Call(x);
                done.Add(x.JmpRel32Placeholder());
                Here(x, run);
                x.MovReg32Reg32(RCX, RBX);
                x.Xor32RegReg(RDX, RDX);
                x.MovReg64Imm64(RAX, (long)HandlerTable);
                x.Mov64BaseIndexScale8(RAX, RAX, RBX);
                x.CallReg(RAX);
                x.Test32RegReg(RAX, RAX);
                done.Add(x.JzRel32Placeholder());
                x.MovReg32Reg32(RCX, RBX);
                iComplete.Call(x);
                Here(x, done);
                x.AddRspImm32(32);
                x.Pop(RBX);
                x.Ret();
            }

            // ================= TryStart(ch): TryStartNextRequest =================
            iTryStart.Place(x);
            {
                var ret = new List<int>();
                EmitDisabled(x, ret);
                x.Mov32(RAX, R15, SActiveMask);
                Bt32(x, RAX, RCX); ret.Add(x.JbRel32Placeholder());
                x.Mov32(RAX, R15, SPendingMask);
                Bt32(x, RAX, RCX); ret.Add(x.JaeRel32Placeholder());
                // The queued start becomes the active request.
                EmitBit(x, RCX, R8);
                x.MovReg32Reg32(RAX, R8);
                x.Not32(RAX);
                x.And32(RAX, R15, SPendingMask);
                x.MovMem32(R15, SPendingMask, RAX);
                EmitPendingCount(x, RCX, 0);
                x.Or32MemReg(R15, SActiveMask, R8);
                EmitBlock(x, RCX, R10);
                x.MovMem64BaseIndexScale8Disp32(R13, RCX, NActive, R10);
                iStart.Jump(x);
                Here(x, ret);
                x.Ret();
            }

            // ================= Queue(ch): QueueDMA =================
            iQueue.Place(x);
            {
                var ret = new List<int>();
                x.Push(RBX);
                x.SubRspImm32(32);
                x.MovReg32Reg32(RBX, RCX);
                EmitRegs(x, RBX, R9);
                x.Mov32(R11, R9, CHCR);
                x.Test32Imm(R11, 0x100); ret.Add(x.JzRel32Placeholder());
                x.Mov64(R8, R15, SNextSequence);
                x.Add64Imm(R8, 1);
                x.MovMem64(R15, SNextSequence, R8);
                // No command FIFO: a start while one is active or queued is not a second request.
                x.Mov32(RAX, R15, SActiveMask);
                x.Or32(RAX, R15, SPendingMask);
                Bt32(x, RAX, RBX); ret.Add(x.JbRel32Placeholder());
                EmitClearBlock(x, RBX);                               // R10 = the block
                x.MovMem64(R10, RSequence, R8);
                x.MovMem32(R10, RChannel, RBX);
                x.MovMem32(R10, RChcr, R11);
                foreach ((int reg, int field) in new[] { (MADR, RMadr), (QWC, RQwc), (TADR, RTadr), (SADR, RSadr) })
                {
                    x.Mov32(RAX, R9, reg);
                    x.MovMem32(R10, field, RAX);
                }
                // A normal-mode start with QWC 0 moves 0x10000 qwords: applied once, to the channel.
                x.CmpMem32Imm8(R10, RQwc, 0);
                int nonZero = x.JnzRel32Placeholder();
                x.Test32Imm(R11, 0xC);
                int notNormal = x.JnzRel32Placeholder();
                x.MovMem32Imm32(R9, QWC, 0x10000);
                x.MovMem32Imm32(R10, RQwc, 0x10000);
                Here(x, nonZero, notNormal);
                EmitFlag(x, RBX, STerminalResumeRetired, 0);
                EmitBit(x, RBX, RAX);
                x.Or32MemReg(R15, SPendingMask, RAX);
                EmitPendingCount(x, RBX, 1);
                x.MovReg32Reg32(RCX, RBX);
                iTryStart.Call(x);
                Here(x, ret);
                x.AddRspImm32(32);
                x.Pop(RBX);
                x.Ret();
            }

            // ================= Resume(ch): ResumeChannel =================
            iResume.Place(x);
            {
                var ret = new List<int>();
                EmitDisabled(x, ret);
                EmitActiveTest(x, RCX, ret);
                EmitBlock(x, RCX, R10);
                x.CmpMem32Imm8(R10, RCompletionScheduled, 0); ret.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(R10, RHandlerExecuting, 0); ret.Add(x.JnzRel32Placeholder());
                EmitRegs(x, RCX, R9);
                x.Mov32(RAX, R9, CHCR);
                x.Test32Imm(RAX, 0x100); ret.Add(x.JzRel32Placeholder());
                x.Push(RBX);
                x.SubRspImm32(32);
                x.MovReg32Reg32(RBX, RCX);
                x.MovReg32Imm32(RDX, 1);
                x.MovReg64Imm64(RAX, (long)HandlerTable);
                x.Mov64BaseIndexScale8(RAX, RAX, RBX);
                x.CallReg(RAX);
                x.Test32RegReg(RAX, RAX);
                int notDone = x.JzRel32Placeholder();
                x.MovReg32Reg32(RCX, RBX);
                iComplete.Call(x);
                Here(x, notDone);
                x.AddRspImm32(32);
                x.Pop(RBX);
                Here(x, ret);
                x.Ret();
            }

            // ================= ScheduleAtomicResume(ch) =================
            iAtomic.Place(x);
            {
                var ret = new List<int>();
                EmitActiveTest(x, RCX, ret);
                EmitBlock(x, RCX, R10);
                x.CmpMem32Imm8(R10, RCompletionScheduled, 0); ret.Add(x.JnzRel32Placeholder());
                x.Movzx32FromMem8BaseIndexDisp(RAX, R15, RCX, SAtomicResumeScheduled);
                x.Test32RegReg(RAX, RAX); ret.Add(x.JnzRel32Placeholder());
                EmitFlag(x, RCX, SAtomicResumeScheduled, 1);
                x.Mov64(R8, R10, RSequence);
                x.Shl64Imm(R8, 4);
                x.Or64RegReg(R8, RCX);
                x.MovReg32Imm32(RCX, 1);
                x.MovReg32Imm32(RDX, AtomicResumeEventKind);
                x.MovReg64Imm64(RAX, EventQueueNative.PushEntry);
                x.JmpReg(RAX);
                Here(x, ret);
                x.Ret();
            }

            // ================= the atomic resume event (RCX = sequence << 4 | ch) =================
            iAtomicEvent.Place(x);
            {
                var ret = new List<int>();
                x.MovReg64Reg64(RDX, RCX);
                x.Shr64Imm(RDX, 4);
                x.And32Imm(RCX, 0xF);
                EmitActiveTest(x, RCX, ret);
                EmitBlock(x, RCX, R10);
                x.Cmp64(RDX, R10, RSequence); ret.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(R10, RCompletionScheduled, 0); ret.Add(x.JnzRel32Placeholder());
                EmitFlag(x, RCX, SAtomicResumeScheduled, 0);
                iResume.Jump(x);
                Here(x, ret);
                x.Ret();
            }

            // ================= Cancel(ch): CancelChannel =================
            iCancel.Place(x);
            {
                x.Push(RBX);
                x.Push(RSI);
                x.SubRspImm32(40);
                x.MovReg32Reg32(RBX, RCX);
                x.Xor32RegReg(RSI, RSI);                               // anything cancelled
                x.Cmp32Imm(RBX, 2);
                int notGif = x.JnzRel32Placeholder();
                x.MovMem8Imm8(R15, SGifDrainWait, 0);
                Here(x, notGif);
                EmitFlag(x, RBX, SAtomicResumeScheduled, 0);
                EmitBit(x, RBX, R8);
                x.Not32(R8);
                x.Mov32(RAX, R15, SActivePumpMask);
                x.And32RegReg(RAX, R8);
                x.MovMem32(R15, SActivePumpMask, RAX);
                // The active request.
                x.Mov32(RAX, R15, SActiveMask);
                Bt32(x, RAX, RBX);
                int noActive = x.JaeRel32Placeholder();
                EmitActiveClear(x, RBX);
                EmitClearBlock(x, RBX);
                EmitFlag(x, RBX, SDmaActive, 0);
                x.Xor32RegReg(R8, R8);
                x.MovMem64BaseIndexScale8Disp32(R15, RBX, SByteCredit, R8);
                x.MovReg32Imm32(RSI, 1);
                Here(x, noActive);
                // A queued start.
                x.Mov32(RAX, R15, SPendingMask);
                Bt32(x, RAX, RBX);
                int noPending = x.JaeRel32Placeholder();
                EmitBit(x, RBX, R8);
                x.Not32(R8);
                x.And32RegReg(RAX, R8);
                x.MovMem32(R15, SPendingMask, RAX);
                EmitPendingCount(x, RBX, 0);
                EmitClearBlock(x, RBX);
                x.MovReg32Imm32(RSI, 1);
                Here(x, noPending);
                x.Test32RegReg(RSI, RSI);
                int none = x.JzRel32Placeholder();
                EmitBit(x, RBX, R8);
                x.Not32(R8);
                x.Mov32(RAX, R15, SPendingStartMask);
                x.And32RegReg(RAX, R8);
                x.MovMem32(R15, SPendingStartMask, RAX);
                EmitRegs(x, RBX, R9);
                x.Mov32(RAX, R9, CHCR);
                x.And32Imm(RAX, ~0x100);
                x.MovMem32(R9, CHCR, RAX);
                Here(x, none);
                x.AddRspImm32(40);
                x.Pop(RSI);
                x.Pop(RBX);
                x.Ret();
            }

            // ================= WriteChcr(ch, EDX value) =================
            iWriteChcr.Place(x);
            {
                x.Push(RBX);
                x.SubRspImm32(32);
                x.MovReg32Reg32(RBX, RCX);
                EmitRegs(x, RBX, R9);
                x.Mov32(RAX, R9, CHCR);
                x.Test32Imm(RAX, 0x100);
                int idle = x.JzRel32Placeholder();
                // Running: only a stop is taken.
                var done = new List<int>();
                x.Test32Imm(RDX, 0x100); done.Add(x.JnzRel32Placeholder());
                EmitSuspendVifChain(x);
                x.Mov32(RAX, R9, CHCR);
                x.And32Imm(RAX, ~0x100);
                x.MovMem32(R9, CHCR, RAX);
                x.MovReg32Reg32(RCX, RBX);
                iCancel.Call(x);
                done.Add(x.JmpRel32Placeholder());
                Here(x, idle);
                x.MovMem32(R9, CHCR, RDX);
                x.Test32Imm(RDX, 0x100); done.Add(x.JzRel32Placeholder());
                x.MovReg32Reg32(RCX, RBX);
                iQueue.Call(x);
                Here(x, done);
                x.AddRspImm32(32);
                x.Pop(RBX);
                x.Ret();
            }

            // ================= Notify(ECX resume): NotifyControlChanged =================
            iNotify.Place(x);
            {
                x.Push(RBX);
                x.Push(RSI);
                x.SubRspImm32(40);
                x.MovReg32Reg32(RSI, RCX);
                iCheck.Call(x);
                var done = new List<int>();
                x.Test32RegReg(RSI, RSI); done.Add(x.JzRel32Placeholder());
                EmitDisabled(x, done);
                x.Xor32RegReg(RBX, RBX);
                int top = x.Position;
                x.MovReg32Reg32(RCX, RBX);
                x.Mov32(RAX, R15, SActiveMask);
                Bt32(x, RAX, RBX);
                int active = x.JbRel32Placeholder();
                iTryStart.Call(x);
                int next = x.JmpRel32Placeholder();
                Here(x, active);
                EmitBlock(x, RBX, R10);
                x.CmpMem32Imm8(R10, RCompletionScheduled, 0);
                int next2 = x.JnzRel32Placeholder();
                iResume.Call(x);
                Here(x, next, next2);
                x.Add32Imm(RBX, 1);
                x.Cmp32Imm(RBX, 10);
                x.PatchRel32(x.JbRel32Placeholder(), top);
                Here(x, done);
                x.AddRspImm32(40);
                x.Pop(RSI);
                x.Pop(RBX);
                x.Ret();
            }

            // ================= WriteCtrl(ECX value): D_CTRL =================
            iWriteCtrl.Place(x);
            {
                x.Mov32(RAX, R14, DCtrl);
                x.Not32(RAX);
                x.And32Imm(RAX, 1);                                     // was disabled
                x.MovReg32Reg32(R8, RAX);
                x.MovMem32(R14, DCtrl, RCX);
                // MFIFO drain: 0 none, 2 VIF1, 3 GIF.
                x.MovReg32Reg32(RAX, RCX);
                x.Shr32Imm(RAX, 2);
                x.And32Imm(RAX, 3);
                x.MovReg32Imm32(RDX, -1);
                x.Cmp32Imm(RAX, 0);
                int store = x.JeRel32Placeholder();
                x.MovReg32Imm32(RDX, 1);
                x.Cmp32Imm(RAX, 2);
                int store2 = x.JeRel32Placeholder();
                x.MovReg32Imm32(RDX, 2);
                x.Cmp32Imm(RAX, 3);
                int store3 = x.JeRel32Placeholder();
                int skip = x.JmpRel32Placeholder();
                Here(x, store, store2, store3);
                x.MovMem32(R13, NMfifoDrain, RDX);
                Here(x, skip);
                x.MovReg32Reg32(RAX, RCX);
                x.Shr32Imm(RAX, 4);
                x.And32Imm(RAX, 3);
                x.MovMem32(R15, SStallControl, RAX);
                x.MovReg32Reg32(RAX, RCX);
                x.Shr32Imm(RAX, 6);
                x.And32Imm(RAX, 3);
                x.MovMem32(R15, SStallDrain, RAX);
                x.MovReg32Reg32(RCX, R8);
                iNotify.Jump(x);
            }

            // ================= WriteStat(ECX value): D_STAT =================
            iWriteStat.Place(x);
            {
                x.Mov32(RAX, R14, DStat);
                x.MovReg32Reg32(RDX, RCX);
                x.And32Imm(RDX, 0xFFFF);
                x.Not32(RDX);
                x.And32RegReg(RAX, RDX);
                x.And32Imm(RCX, unchecked((int)0xFFFF0000));
                x.Xor32RegReg(RAX, RCX);
                x.MovMem32(R14, DStat, RAX);
                iCheck.Jump(x);
            }

            // ================= WritePcr(ECX value): D_PCR =================
            iWritePcr.Place(x);
            x.MovMem32(R14, DPcr, RCX);
            iCheck.Jump(x);

            // ================= WriteEnable(ECX value): D_ENABLEW =================
            iWriteEnable.Place(x);
            {
                x.Mov32(R8, R13, NEnable);
                x.Shr32Imm(R8, 16);
                x.And32Imm(R8, 1);                                      // was suspended
                x.MovMem32(R13, NEnable, RCX);
                x.MovMem32(R14, DEnable, RCX);
                x.MovReg32Reg32(RCX, R8);
                iNotify.Jump(x);
            }

            // ================= Advance: the pending-start sweep =================
            iAdvance.Place(x);
            {
                var ret = new List<int>();
                EmitDisabled(x, ret);
                x.Mov32(RAX, R15, SPendingStartMask);
                x.Test32RegReg(RAX, RAX); ret.Add(x.JzRel32Placeholder());
                x.Push(RBX);
                x.Push(RSI);
                x.SubRspImm32(40);
                x.MovReg32Reg32(RSI, RAX);
                x.MovMem32Imm32(R15, SPendingStartMask, 0);
                int top = x.Position;
                Bsf32(x, RBX, RSI);
                EmitBit(x, RBX, RAX);
                x.Not32(RAX);
                x.And32RegReg(RSI, RAX);
                x.MovReg32Reg32(RCX, RBX);
                iTryStart.Call(x);
                x.Test32RegReg(RSI, RSI);
                x.PatchRel32(x.JnzRel32Placeholder(), top);
                x.AddRspImm32(40);
                x.Pop(RSI);
                x.Pop(RBX);
                Here(x, ret);
                x.Ret();
            }

            foreach (Sub s in new[] { iCheck, iCompleteActive, iCompleteScheduled, iMark, iFinish, iComplete, iStart, iTryStart,
                iQueue, iResume, iAtomic, iAtomicEvent, iCancel, iWriteChcr, iNotify, iWriteCtrl, iWriteStat, iWritePcr,
                iWriteEnable, iAdvance })
                s.Patch(x);

            IntPtr code = JITx86ExecutableMemory.AllocateRaw(x.Code.ToArray());
            var labels = new List<string>(entries.Keys);
            var offsets = new List<int>(entries.Values);
            JITx86ExecutableMemory.NameRegionLabels(code, "EE DMAC", labels.ToArray(), offsets.ToArray());
            long b = (long)code;
            WriteChcr = (delegate* unmanaged<int, uint, void>)(b + entries["WriteChcr"]);
            Queue = (delegate* unmanaged<int, void>)(b + entries["Queue"]);
            Resume = (delegate* unmanaged<int, void>)(b + entries["Resume"]);
            Complete = (delegate* unmanaged<int, void>)(b + entries["Complete"]);
            Finish = (delegate* unmanaged<int, void>)(b + entries["Finish"]);
            MarkComplete = (delegate* unmanaged<int, int, void>)(b + entries["MarkComplete"]);
            ScheduleAtomicResume = (delegate* unmanaged<int, void>)(b + entries["ScheduleAtomicResume"]);
            Cancel = (delegate* unmanaged<int, void>)(b + entries["Cancel"]);
            CheckInterrupt = (delegate* unmanaged<void>)(b + entries["CheckInterrupt"]);
            WriteCtrl = (delegate* unmanaged<uint, void>)(b + entries["WriteCtrl"]);
            WriteStat = (delegate* unmanaged<uint, void>)(b + entries["WriteStat"]);
            WritePcr = (delegate* unmanaged<uint, void>)(b + entries["WritePcr"]);
            WriteEnable = (delegate* unmanaged<uint, void>)(b + entries["WriteEnable"]);
            Advance = (delegate* unmanaged<void>)(b + entries["Advance"]);
            CompleteEvent = (delegate* unmanaged<ulong, void>)(b + entries["CompleteEvent"]);
            AtomicResumeEvent = (delegate* unmanaged<ulong, void>)(b + entries["AtomicEvent"]);
            QueueEntry = b + entries["Queue"];
            ResumeEntry = b + entries["Resume"];
            CompleteEntry = b + entries["Complete"];
            FinishEntry = b + entries["Finish"];
            MarkCompleteEntry = b + entries["MarkComplete"];
            ScheduleAtomicResumeEntry = b + entries["ScheduleAtomicResume"];
            CheckInterruptEntry = b + entries["CheckInterrupt"];
            CancelEntry = b + entries["Cancel"];
            ManagedHandlerStub = b + eStub;
            for (int ch = 0; ch < 10; ch++)
                if (HandlerTable[ch] == 0)
                    HandlerTable[ch] = ManagedHandlerStub;
            EventQueueNative.RegisterKind(CompleteEventKind, b + entries["CompleteEvent"]);
            EventQueueNative.RegisterKind(AtomicResumeEventKind, b + entries["AtomicEvent"]);
        }

        // A stop only suspends a channel: the next start goes on from its registers. A VIF
        // chain waiting between a tag's own VIF words, which VIF has taken, and its payload
        // is past that tag, so the registers move past it as the tag's read leaves them:
        // MADR and QWC on the payload, TADR on the tag after it, CALL and RET through the
        // ASRs. Left on the tag, the next start sent its VIF words a second time. An END
        // keeps TADR (a program that appends to a chain rewrites that tag and starts again).
        // EBX the channel, R9 its registers. RAX, RCX, RDX, R8, R10, R11.
        private static void EmitSuspendVifChain(X64Emitter x)
        {
            var none = new List<int>();
            x.Cmp32Imm(RBX, 1); none.Add(x.JaRel32Placeholder());
            EmitActiveTest(x, RBX, none);
            EmitBlock(x, RBX, R10);
            x.CmpMem32Imm8(R10, RVifChainResume, 0); none.Add(x.JzRel32Placeholder());
            x.CmpMem32Imm8(R10, RVifChainMfifoResume, 0); none.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R10, RVifChainSkipTte, 0); none.Add(x.JzRel32Placeholder());

            // The tag: EAX its low word, R11 ADDR, ECX where it is.
            x.Mov32(RCX, R10, RVifChainTagAddr);
            x.MovReg32Reg32(RDX, RCX);
            x.Cmp32Imm(RDX, 0x01FFFFF0);
            int spr = x.JaRel32Placeholder();
            x.MovReg64Imm64(R8, (long)RAM.EE);
            int read = x.JmpRel32Placeholder();
            Here(x, spr);
            x.Cmp32Imm(RDX, 0x10000000); none.Add(x.JbRel32Placeholder());
            x.And32Imm(RDX, 0x3FF0);
            x.MovReg64Imm64(R8, (long)RAM.EE_SCRATCHPAD);
            Here(x, read);
            x.Mov32BaseIndex(RAX, R8, RDX);
            x.Mov32BaseIndexDisp(R11, R8, RDX, 4);
            EmitAlign(x, R11, R11);

            // EDX the qword after the tag, R10 the one after a payload that follows it.
            EmitIncrementImm(x, RCX, 16, RDX);
            x.MovReg32Reg32(R8, RAX);
            x.And32Imm(R8, 0xFFFF);
            x.MovMem32(R9, QWC, R8);
            x.Shl32Imm(R8, 4);
            EmitIncrementReg(x, RDX, R8, R10);
            x.Shr32Imm(RAX, 28);
            x.And32Imm(RAX, 7);

            // REFE, REF and REFS: the payload at ADDR, the next tag right after this one.
            var refs = new List<int>();
            foreach (int id in new[] { 0, 3, 4 })
            {
                x.Cmp32Imm(RAX, id);
                refs.Add(x.JeRel32Placeholder());
            }
            x.MovMem32(R9, MADR, RDX);
            var next = new List<int>();
            x.Cmp32Imm(RAX, 7); none.Add(x.JeRel32Placeholder());
            x.Cmp32Imm(RAX, 1);
            int cnt = x.JeRel32Placeholder();
            x.Cmp32Imm(RAX, 2);
            next.Add(x.JeRel32Placeholder());
            x.Mov32(R8, R9, CHCR);
            x.MovReg32Reg32(RDX, R8);
            x.And32Imm(RDX, 0x30);                                    // ASP * 16: the ASR's offset
            x.Add64RegReg(RDX, R9);
            x.Cmp32Imm(RAX, 6);
            int ret = x.JeRel32Placeholder();
            // CALL: ASR[ASP] = the tag after the payload, on to ADDR.
            x.Test32Imm(R8, 0x20); none.Add(x.JnzRel32Placeholder());
            x.MovMem32(RDX, ASR0, R10);
            x.Add32Imm(R8, 0x10);
            x.MovMem32(R9, CHCR, R8);
            Here(x, next);
            x.MovMem32(R9, TADR, R11);
            none.Add(x.JmpRel32Placeholder());
            // RET: back to ASR[ASP - 1]; with none it ends the chain.
            Here(x, ret);
            x.Test32Imm(R8, 0x30); none.Add(x.JzRel32Placeholder());
            x.Sub32Imm(R8, 0x10);
            x.MovMem32(R9, CHCR, R8);
            x.Mov32(RAX, RDX, ASR0 - 0x10);
            x.MovMem32(R9, TADR, RAX);
            none.Add(x.JmpRel32Placeholder());
            Here(x, cnt);
            x.MovMem32(R9, TADR, R10);
            none.Add(x.JmpRel32Placeholder());
            Here(x, refs);
            x.MovMem32(R9, MADR, R11);
            x.MovMem32(R9, TADR, RDX);
            Here(x, none);
        }

        // dst = the channel's registers in the window.
        private static void EmitRegs(X64Emitter x, X64Reg ch, X64Reg dst)
        {
            x.MovReg64Imm64(dst, (long)BaseTable);
            x.Mov32BaseIndexScale4(dst, dst, ch);
            x.Add64RegReg(dst, R14);
        }

        // dst = the channel's block.
        private static void EmitBlock(X64Emitter x, X64Reg ch, X64Reg dst)
        {
            x.Imul32RegRegImm32(dst, ch, RSize);
            x.Add64RegReg(dst, R15);
            if (SBlocks != 0)
                x.Add64Imm(dst, SBlocks);
        }

        // dst = 1 << ch. Clobbers ECX (the shift count) unless ch is ECX.
        private static void EmitBit(X64Emitter x, X64Reg ch, X64Reg dst)
        {
            if (ch != RCX)
                x.MovReg32Reg32(RCX, ch);
            x.MovReg32Imm32(dst, 1);
            x.Shl32Cl(dst);
        }

        // Jumps to `none` when the channel has no active request. RAX.
        private static void EmitActiveTest(X64Emitter x, X64Reg ch, List<int> none)
        {
            x.Mov32(RAX, R15, SActiveMask);
            Bt32(x, RAX, ch);
            none.Add(x.JaeRel32Placeholder());
        }

        // Jumps to `disabled` while the DMAC is suspended or D_CTRL.DMAE is off. RAX.
        private static void EmitDisabled(X64Emitter x, List<int> disabled)
        {
            x.Mov32(RAX, R13, NEnable);
            x.Test32Imm(RAX, 0x10000); disabled.Add(x.JnzRel32Placeholder());
            x.Mov32(RAX, R14, DCtrl);
            x.Test32Imm(RAX, 1); disabled.Add(x.JzRel32Placeholder());
        }

        // The channel's byte flag at `field` = value. R11.
        private static void EmitFlag(X64Emitter x, X64Reg ch, int field, byte value)
        {
            x.MovReg64Reg64(R11, R15);
            x.Add64RegReg(R11, ch);
            x.MovMem8Imm8(R11, field, value);
        }

        // No active request on the channel (its mask bit and DmacRuntimeState.Active). RAX, RCX, RDX, R8.
        private static void EmitActiveClear(X64Emitter x, X64Reg ch)
        {
            EmitBit(x, ch, RAX);
            x.Not32(RAX);
            x.Mov32(RDX, R15, SActiveMask);
            x.And32RegReg(RDX, RAX);
            x.MovMem32(R15, SActiveMask, RDX);
            x.Xor32RegReg(R8, R8);
            x.MovMem64BaseIndexScale8Disp32(R13, ch, NActive, R8);
        }

        // The channel's block zeroed; R10 = the block.
        private static void EmitClearBlock(X64Emitter x, X64Reg ch)
        {
            EmitBlock(x, ch, R10);
            x.PxorXmm(0, 0);
            for (int i = 0; i < RSize; i += 16)
                x.MovdquStore(R10, i, 0);
        }

        // DmacRuntimeState.PendingCount[ch] = value. R11.
        private static void EmitPendingCount(X64Emitter x, X64Reg ch, int value)
        {
            x.MovReg32Imm32(R11, value);
            x.MovMem32BaseIndexScale4Disp32(R13, ch, NPendingCount, R11);
        }

        // A queued start on the channel goes to the next sweep. RAX, RCX.
        private static void EmitPendingToStart(X64Emitter x, X64Reg ch)
        {
            x.Mov32(RAX, R15, SPendingMask);
            Bt32(x, RAX, ch);
            int none = x.JaeRel32Placeholder();
            EmitBit(x, ch, RAX);
            x.Or32MemReg(R15, SPendingStartMask, RAX);
            Here(x, none);
        }
    }
}
