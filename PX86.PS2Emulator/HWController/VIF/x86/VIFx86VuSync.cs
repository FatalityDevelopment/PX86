using PX86;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;
using Vu1 = PX86.PS2Emulator.VU.VU1.VU1;

namespace PX86.PS2Emulator.HWController
{
    // ======================================================================================
    //  The VU-synchronised VIF1 commands in the emitted parser: MSCAL, MSCALF, MSCNT, FLUSH
    //  and FLUSHA, as ProcessWord -> ProcessCommand (Commands.cs) and Micro.cs run them for a
    //  word without the I bit.
    //
    //  The command waits (latched as waitingExecCommand) while VU1 is busy, or for FLUSH /
    //  FLUSHA / MSCALF while the GIF paths they test are busy. FLUSH's test (IsPath1Or2Busy)
    //  first brings a running VU1 up to the EE, so FLUSH is taken here only with VU1 stopped. Otherwise MSCAL/MSCALF/MSCNT do the
    //  launch bookkeeping (PrepareMicroStart: ITOP, TOP, TOPS and the double-buffer flag),
    //  queue the start and take it straight off the queue (ExecuteQueuedVu), and start or
    //  continue VU1 (StartMicro / ResumeMicro with PrepareVu1Program's smartV2 path) --
    //  ending with the launch's one-boundary yield (microLaunchJustStarted). The parser
    //  returns after a latch or a launch; its caller retains the rest as after ProcessWord.
    //
    //  Left to managed code, decided before the first state write: VIF0; VU1 not on smartV2
    //  or on its thread; a start already queued; an EE micro upload in flight; a launch pair
    //  smartV2 has not compiled; and a launch ExecuteQueuedVu would run VU1 inline for (that
    //  run calls managed code, which the parser's SuppressGCTransition callers forbid).
    // ======================================================================================
    internal static unsafe partial class VIFx86
    {
        internal static class VuSyncContext
        {
            internal static Vu1.RuntimeState* Vu1Run;
            internal static PX86.PS2Emulator.VU.VU1.VectorUnit_Registers* Vu1Regs;
            internal static byte* Vu0VpuStat;
            internal static uint* EeCount;
            internal static Vu1.SmartV2_IndexEntry* Rows;
            internal static int* BatchRegion;
            internal static GifRuntimeState* Gif;
            internal static bool Available;

            internal static void Capture()
            {
                Vu1 vu1 = Vif.LinkedVu1;
                PX86.PS2Emulator.VU.VU0.VU0 vu0 = Vif.LinkedVu0;
                Gif gif = PX86.PS2Emulator.HWController.Gif.instance;
                uint* ee = Vif.EeCountAddress;
                Available = false;
                if (vu1 == null || vu1.runState == null || vu1.v1registers == null || vu1.SmartV2_Table == null ||
                    vu0 == null || vu0.v0registers == null || gif == null || gif.runState == null || ee == null ||
                    unitCommit[1] == 0)
                    return;
                Vu1Run = vu1.runState;
                Vu1Regs = vu1.v1registers;
                Vu0VpuStat = (byte*)vu0.v0registers + Marshal.OffsetOf<PX86.PS2Emulator.VU.VU0.VectorUnit_Registers>(
                    nameof(PX86.PS2Emulator.VU.VU0.VectorUnit_Registers.VPU_STAT));
                EeCount = ee;
                Rows = vu1.SmartV2_Table;
                BatchRegion = Vif.GetVu1MicroProgramCache(vu1).SmartV2BatchRegionSlot;
                Gif = gif.runState;
                Available = true;
            }
        }

        private static int Vr(string f) => (int)Marshal.OffsetOf<Vu1.RuntimeState>(f);
        private static int Rg(string f) => (int)Marshal.OffsetOf<PX86.PS2Emulator.VU.VU1.VectorUnit_Registers>(f);
        private static int Gr(string f) => (int)Marshal.OffsetOf<GifRuntimeState>(f);
        private static int Gp(int path, string f) => Gr("Path" + path) + (int)Marshal.OffsetOf<GifPathNative>(f);

        private const uint VpsIdle = 0, VpsWait = 1, VpsDecode = 2;

        // RAX the command, RCX its CMD, R15D its slot, RDI its index, RBX the unit state.
        // Exits (to the parser's exit, RDI unchanged) before writing anything when the
        // command is not taken here.
        private static void EmitVuSync(X64Emitter x, List<int> exits, nint stateAddress)
        {
            const int SpillCatchUp = SpillRun;
            const int SpillGifWait = SpillVectors, SpillVuBlocked = SpillWordIndex,
                SpillLaunchTop = SpillSourceBytes, SpillLaunchItop = SpillDone;

            x.MovMem32(RBP, SpillCommand, RAX);
            // smartV2, not on VU1's thread, no start queued.
            x.MovReg64Imm64(R8, (long)Vif.SchedulerNative);
            x.CmpMem32Imm8(R8, 8, 3); exits.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R8, 12, 0); exits.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(RBX, Off(nameof(VifRuntimeState.QueuedVuCount)), 0); exits.Add(x.JnzRel32Placeholder());

            // gifSyncWait: FLUSHA IsAnyPathBusy, MSCALF IsPath1Or2BusySynchronous, FLUSH
            // IsPath1Or2Busy -- with VU1 stopped its SyncVu1ToEe does nothing and the test is
            // MSCALF's.
            x.Xor32RegReg(R10, R10);
            x.MovReg64Imm64(R9, (long)VuSyncContext.Gif);
            x.Cmp32Imm(RCX, 0x11);
            int notFlush = x.JnzRel32Placeholder();
            x.MovReg64Imm64(RDX, (long)VuSyncContext.Vu1Run);
            x.CmpMem32Imm8(RDX, Vr(nameof(Vu1.RuntimeState.Running)), 0);
            exits.Add(x.JnzRel32Placeholder());
            EmitGifBusy(x, anyPath: false);
            int flushGifDone = x.JmpRel32Placeholder();
            x.PatchRel32(notFlush, x.Position);
            x.Cmp32Imm(RCX, 0x13);
            int notFlusha = x.JnzRel32Placeholder();
            EmitGifBusy(x, anyPath: true);
            int gifDone = x.JmpRel32Placeholder();
            x.PatchRel32(notFlusha, x.Position);
            x.Cmp32Imm(RCX, 0x15);
            int notMscalf = x.JnzRel32Placeholder();
            EmitGifBusy(x, anyPath: false);
            x.PatchRel32(notMscalf, x.Position);
            x.PatchRel32(gifDone, x.Position);
            x.PatchRel32(flushGifDone, x.Position);

            // vuBlocked: VU1's busy bit, or Running.
            x.Xor32RegReg(R11, R11);
            x.MovReg64Imm64(RDX, (long)VuSyncContext.Vu1Regs);
            x.Mov32(RAX, RDX, Rg(nameof(PX86.PS2Emulator.VU.VU1.VectorUnit_Registers.VPU_STAT)));
            x.Test32Imm(RAX, 0x100);
            int blocked = x.JnzRel32Placeholder();
            x.MovReg64Imm64(RDX, (long)VuSyncContext.Vu1Run);
            x.CmpMem32Imm8(RDX, Vr(nameof(Vu1.RuntimeState.Running)), 0);
            int notBlocked = x.JzRel32Placeholder();
            x.PatchRel32(blocked, x.Position);
            x.MovReg32Imm32(R11, 1);
            x.PatchRel32(notBlocked, x.Position);
            x.MovMem32(RBP, SpillGifWait, R10);
            x.MovMem32(RBP, SpillVuBlocked, R11);
            x.MovReg32Reg32(RAX, R10);
            x.Or32RegReg(RAX, R11);
            int toLatch = x.JnzRel32Placeholder();

            // ---- taken: the launch's preconditions (FLUSH / FLUSHA have none) ----
            x.Mov32(RCX, RBP, SpillCommand);
            x.Shr32Imm(RCX, 24);
            x.And32Imm(RCX, 0x7F);
            x.Cmp32Imm(RCX, 0x13);
            int flushaTaken = x.JzRel32Placeholder();
            x.Cmp32Imm(RCX, 0x11);
            int flushTaken = x.JzRel32Placeholder();
            // No EE micro upload to complete (CompleteEeMicroUpload).
            x.CmpMem32Imm8(R8, 16, 0); exits.Add(x.JgeRel32Placeholder());
            // smartV2 has an entry at the launch pair (SmartV2EnsureEntry's first test).
            x.Cmp32Imm(RCX, 0x17);
            int pairOfMscnt = x.JzRel32Placeholder();
            x.Mov32(RAX, RBP, SpillCommand);
            x.And32Imm(RAX, 0x7FF);                                      // (imm << 3 & 0x3FFF) >> 3
            int havePair = x.JmpRel32Placeholder();
            x.PatchRel32(pairOfMscnt, x.Position);
            x.MovReg64Imm64(RDX, (long)VuSyncContext.Vu1Regs);
            x.Mov32(RAX, RDX, Rg(nameof(PX86.PS2Emulator.VU.VU1.VectorUnit_Registers.position)));
            x.Shr32Imm(RAX, 1);
            x.And32Imm(RAX, 0x7FF);
            x.PatchRel32(havePair, x.Position);
            x.Shl64Imm(RAX, 5);                                          // 32-byte rows
            x.MovReg64Imm64(RDX, (long)VuSyncContext.Rows);
            x.Add64RegReg(RDX, RAX);
            x.CmpMem64Imm8(RDX, (int)Marshal.OffsetOf<Vu1.SmartV2_IndexEntry>(nameof(Vu1.SmartV2_IndexEntry.Entry)), 0);
            exits.Add(x.JeRel32Placeholder());
            // ExecuteQueuedVu's catch-up run: (queueProcessing || VIF1 DMA handler) &&
            // InScheduler && StopCountValid. Run here only when the emitted walk called the
            // parser (SchedulerNative[5]); its other callers forbid the managed code a VU1
            // run reaches.
            x.MovMem32Imm32(RBP, SpillCatchUp, 0);
            x.CmpMem32Imm8(RBX, Off(nameof(VifRuntimeState.QueueProcessing)), 0);
            int catchUpCaller = x.JnzRel32Placeholder();
            x.MovReg64Imm64(RDX, (long)Dmac.Native);
            x.Mov64(RDX, RDX, 8);                                        // Active[1]
            x.Test64RegReg(RDX, RDX);
            int noCatchUp = x.JzRel32Placeholder();
            x.CmpMem32Imm8(RDX, (int)Marshal.OffsetOf<Dmac.DmaRequestNative>(nameof(Dmac.DmaRequestNative.HandlerExecuting)), 0);
            int noCatchUp2 = x.JzRel32Placeholder();
            x.PatchRel32(catchUpCaller, x.Position);
            x.CmpMem32Imm8(R8, 0, 0);                                    // InScheduler
            int noCatchUp3 = x.JzRel32Placeholder();
            x.MovReg64Imm64(RDX, (long)VuSyncContext.Vu1Run);
            x.CmpMem32Imm8(RDX, Vr(nameof(Vu1.RuntimeState.StopCountValid)), 0);
            int noCatchUp4 = x.JzRel32Placeholder();
            x.CmpMem32Imm8(R8, 20, 0);
            exits.Add(x.JzRel32Placeholder());
            x.MovMem32Imm32(RBP, SpillCatchUp, 1);
            x.PatchRel32(noCatchUp4, x.Position);
            x.PatchRel32(noCatchUp, x.Position);
            x.PatchRel32(noCatchUp2, x.Position);
            x.PatchRel32(noCatchUp3, x.Position);
            x.PatchRel32(flushaTaken, x.Position);
            x.PatchRel32(flushTaken, x.Position);

            // ---- ProcessWord / ProcessCommand ----
            // ProcessWord's slot -- not for a held command retried (ProcessCommand alone).
            x.CmpMem32Imm8(RBP, SpillRetryHeld, 0);
            int heldSlot = x.JnzRel32Placeholder();
            EmitWordSlot(x);
            x.PatchRel32(heldSlot, x.Position);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.GifWait)), 0);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.DirectGifWait)), 0);
            x.Mov32(RAX, RBP, SpillCommand);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.PendingCommand)), RAX);
            x.MovReg32Reg32(RDX, RAX);
            x.And32Imm(RDX, 0xFFFF);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.PendingImmediate)), RDX);
            x.MovReg32Reg32(RDX, RAX);
            x.Shr32Imm(RDX, 16);
            x.And32Imm(RDX, 0xFF);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.PendingNum)), RDX);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.Num)), RDX);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.PendingCommandCode)), RCX);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.Code)), RAX);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.Vps)), (int)VpsDecode);
            x.Cmp32Imm(RCX, 0x13);
            int toTail = x.JzRel32Placeholder();                         // FLUSHA: ExecuteQueuedVu, queue empty
            x.Cmp32Imm(RCX, 0x11);
            int flushToTail = x.JzRel32Placeholder();                    // FLUSH: the same

            // ---- PrepareMicroStart ----
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.VuExecuting)), 1);
            x.Mov32(RAX, RBX, Off(nameof(VifRuntimeState.Itops)));
            x.And32Imm(RAX, 0x3FF);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.Itop)), RAX);
            x.MovMem32(RBP, SpillLaunchItop, RAX);
            x.Mov32(RAX, RBX, Off(nameof(VifRuntimeState.Tops)));
            x.And32Imm(RAX, 0x3FF);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.Top)), RAX);
            x.MovMem32(RBP, SpillLaunchTop, RAX);
            x.Mov32(RAX, RBX, Off(nameof(VifRuntimeState.BaseReg)));
            x.CmpMem32Imm8(RBX, Off(nameof(VifRuntimeState.DoubleBufferFlag)), 0);
            int dbfClear = x.JzRel32Placeholder();
            x.And32Imm(RAX, 0x3FF);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.Tops)), RAX);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.DoubleBufferFlag)), 0);
            int dbfDone = x.JmpRel32Placeholder();
            x.PatchRel32(dbfClear, x.Position);
            x.Add32(RAX, RBX, Off(nameof(VifRuntimeState.Ofst)));
            x.And32Imm(RAX, 0x3FF);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.Tops)), RAX);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.DoubleBufferFlag)), 1);
            x.PatchRel32(dbfDone, x.Position);
            x.MovReg64Imm64(RAX, (long)unitCommit[1]);
            x.CallReg(RAX);

            // ---- EnqueueVuStart + ExecuteQueuedVu: the start goes in and straight out; its
            // slot ends cleared as it began, head and tail each step one ----
            foreach (string cursor in new[] { nameof(VifRuntimeState.QueuedVuHead), nameof(VifRuntimeState.QueuedVuTail) })
            {
                x.Mov32(RAX, RBX, Off(cursor));
                x.Add32Imm(RAX, 1);
                x.And32Imm(RAX, 63);
                x.MovMem32(RBX, Off(cursor), RAX);
            }
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.QueuedVuUnpackCalls)), 0);
            x.MovReg64Imm64(RDX, (long)VuSyncContext.Vu1Regs);
            x.Mov32(RAX, RBP, SpillLaunchTop);
            x.MovMem16FromReg16(RDX, Rg(nameof(PX86.PS2Emulator.VU.VU1.VectorUnit_Registers.TOP)), RAX);
            x.Mov32(RAX, RBP, SpillLaunchItop);
            x.MovMem16FromReg16(RDX, Rg(nameof(PX86.PS2Emulator.VU.VU1.VectorUnit_Registers.ITOP)), RAX);

            // ---- StartMicro (MSCAL/MSCALF) / ResumeMicro (MSCNT) ----
            x.MovReg64Imm64(R9, (long)VuSyncContext.Vu1Run);
            x.Mov32(RCX, RBP, SpillCommand);
            x.Shr32Imm(RCX, 24);
            x.And32Imm(RCX, 0x7F);
            x.Cmp32Imm(RCX, 0x17);
            int resume = x.JzRel32Placeholder();
            x.Mov32(RAX, RBP, SpillCommand);
            x.And32Imm(RAX, 0xFFFF);
            x.Shl32Imm(RAX, 3);                                          // byte address
            x.MovReg32Reg32(RCX, RAX);
            x.And32Imm(RCX, 0x3FFF);
            x.Shr32Imm(RCX, 2);
            x.MovMem32(RDX, Rg(nameof(PX86.PS2Emulator.VU.VU1.VectorUnit_Registers.position)), RCX);
            x.MovReg32Reg32(RCX, RAX);
            x.Shr32Imm(RCX, 3);
            x.And32Imm(RCX, 0x7FF);
            x.MovMem32(RDX, Rg(nameof(PX86.PS2Emulator.VU.VU1.VectorUnit_Registers.TPC)), RCX);
            // A fresh start clears the FMAC pipe and every branch and stop latch.
            int fmac = Rg(nameof(PX86.PS2Emulator.VU.VU1.VectorUnit_Registers.FmacPipe));
            int fmacBytes = Marshal.SizeOf<PX86.PS2Emulator.VU.VU1.VU1.FmacPipe>();
            x.Xor32RegReg(RAX, RAX);
            for (int b = 0; b + 8 <= fmacBytes; b += 8) x.MovMem64(RDX, fmac + b, RAX);
            for (int b = fmacBytes & ~7; b < fmacBytes; b += 4) x.MovMem32(RDX, fmac + b, RAX);
            foreach (string latch in new[] { nameof(Vu1.RuntimeState.BranchPending), nameof(Vu1.RuntimeState.DelayBranchPending),
                         nameof(Vu1.RuntimeState.DelayBranchTarget), nameof(Vu1.RuntimeState.EndsAfterPair),
                         nameof(Vu1.RuntimeState.TBitPending), nameof(Vu1.RuntimeState.DBitPending) })
                x.MovMem32Imm32(R9, Vr(latch), 0);
            int started = x.JmpRel32Placeholder();
            x.PatchRel32(resume, x.Position);
            x.Mov32(RAX, RDX, Rg(nameof(PX86.PS2Emulator.VU.VU1.VectorUnit_Registers.position)));
            x.Shr32Imm(RAX, 1);
            x.And32Imm(RAX, 0x7FF);
            x.MovMem32(RDX, Rg(nameof(PX86.PS2Emulator.VU.VU1.VectorUnit_Registers.TPC)), RAX);
            x.PatchRel32(started, x.Position);
            // PrepareVu1Program, smartV2: the batch dropped, the entry resolved (tested above).
            x.MovReg64Imm64(RAX, (long)VuSyncContext.BatchRegion);
            x.MovMem32Imm32(RAX, 0, -1);
            x.MovMem64Imm32(R9, Vr(nameof(Vu1.RuntimeState.SmartResume)), 0);
            // The clock levelled with the EE; Running; the busy bit here and in VU0's VPU_STAT.
            x.MovReg64Imm64(RAX, (long)VuSyncContext.EeCount);
            x.Mov32(RAX, RAX, 0);
            x.MovMem32(R9, Vr(nameof(Vu1.RuntimeState.Count)), RAX);
            x.MovMem32Imm32(R9, Vr(nameof(Vu1.RuntimeState.Running)), 1);
            x.MovMem32Imm32(R9, Vr(nameof(Vu1.RuntimeState.Stalled)), 0);
            int vpu = Rg(nameof(PX86.PS2Emulator.VU.VU1.VectorUnit_Registers.VPU_STAT));
            x.Mov32(RAX, RDX, vpu);
            x.And32Imm(RAX, unchecked((int)~0xFF00u));
            x.Or32Imm(RAX, 0x100);
            x.MovMem32(RDX, vpu, RAX);
            x.MovReg64Imm64(RAX, (long)VuSyncContext.Vu0VpuStat);
            x.LockOrMem32Imm32(RAX, 0, 0x100);
            // ExecuteQueuedVu's tail. The catch-up run: VU1 from its stop cycle (never before
            // the slice began) up to the EE; a program that stops inside it needs no yield.
            x.MovMem32Imm32(R9, Vr(nameof(Vu1.RuntimeState.StopCountValid)), 0);
            x.CmpMem32Imm8(RBP, SpillCatchUp, 0);
            int plainLaunch = x.JzRel32Placeholder();
            x.Mov32(RAX, R9, Vr(nameof(Vu1.RuntimeState.StopCount)));
            x.MovReg64Imm64(RDX, (long)Vif.SchedulerNative);
            x.Mov32(RCX, RDX, 4);                                        // SchedulerSliceStart
            x.MovReg32Reg32(R10, RAX);
            x.Sub32RegReg(R10, RCX);
            int startInSlice = x.JnsRel32Placeholder();
            x.MovReg32Reg32(RAX, RCX);
            x.PatchRel32(startInSlice, x.Position);
            x.MovReg64Imm64(RDX, (long)VuSyncContext.EeCount);
            x.Mov32(RCX, RDX, 0);
            x.Sub32RegReg(RCX, RAX);
            x.Cmp32Imm(RCX, 0);
            int nothingOwed = x.JleRel32Placeholder();
            x.MovMem32(R9, Vr(nameof(Vu1.RuntimeState.Count)), RAX);
            x.MovReg64Imm64(RAX, (long)Vu1.SmartV2RunChainSlot);
            x.Mov64(RAX, RAX, 0);
            x.CallReg(RAX);
            x.MovReg64Imm64(R9, (long)VuSyncContext.Vu1Run);
            x.CmpMem32Imm8(R9, Vr(nameof(Vu1.RuntimeState.Running)), 0);
            int stillRunning = x.JnzRel32Placeholder();
            int finishedHere = x.JmpRel32Placeholder();
            x.PatchRel32(stillRunning, x.Position);
            x.PatchRel32(nothingOwed, x.Position);
            x.PatchRel32(plainLaunch, x.Position);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.MicroLaunchJustStarted)), 1);
            x.PatchRel32(finishedHere, x.Position);

            // ---- ProcessCommand's tail: VPS idle; the parser returns past the command ----
            x.PatchRel32(toTail, x.Position);
            x.PatchRel32(flushToTail, x.Position);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.Vps)), (int)VpsIdle);
            x.Add32Imm(RDI, 1);
            exits.Add(x.JmpRel32Placeholder());

            // ---- latched: waits for VU1 (deferredWaitForVu) and/or the GIF (gifWait) ----
            x.PatchRel32(toLatch, x.Position);
            // ProcessWord's slot -- not for a held command retried (ProcessCommand alone).
            x.CmpMem32Imm8(RBP, SpillRetryHeld, 0);
            int heldSlot2 = x.JnzRel32Placeholder();
            EmitWordSlot(x);
            x.PatchRel32(heldSlot2, x.Position);
            x.Mov32(RAX, RBP, SpillCommand);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.WaitingExecCommand)), RAX);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.WaitingExecCommandValid)), 1);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.Code)), RAX);
            x.Shr32Imm(RAX, 16);
            x.And32Imm(RAX, 0xFF);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.Num)), RAX);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.Vps)), (int)VpsWait);
            x.Mov32(RAX, RBP, SpillVuBlocked);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.DeferredWaitForVu)), RAX);
            x.Mov32(RAX, RBP, SpillGifWait);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.GifWait)), RAX);
            x.MovReg64Imm64(RAX, (long)unitCommit[1]);
            x.CallReg(RAX);
            x.Add32Imm(RDI, 1);
            exits.Add(x.JmpRel32Placeholder());
        }

        // ProcessWord's prologue: activeWordInQword = slot, streamWordOffset = slot + 1.
        private static void EmitWordSlot(X64Emitter x)
        {
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.ActiveWordInQword)), R15);
            x.MovReg32Reg32(RAX, R15);
            x.Add32Imm(RAX, 1);
            x.And32Imm(RAX, 3);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.StreamWordOffset)), RAX);
        }

        // R10D = 1 when the GIF paths the command tests are busy (R9 = GifRuntimeState*):
        // IsPath1Or2BusySynchronous, or with anyPath IsAnyPathBusy.
        private static void EmitGifBusy(X64Emitter x, bool anyPath)
        {
            var busy = new List<int>();
            x.CmpMem32Imm8(R9, Gr(nameof(GifRuntimeState.PendingPath1Publications)), 0); busy.Add(x.JnzRel32Placeholder());
            for (int p = 1; p <= 2; p++)
            {
                if (p == 1) { x.CmpMem32Imm8(R9, Gr(nameof(GifRuntimeState.Path1StagedPending)), 0); busy.Add(x.JnzRel32Placeholder()); }
                x.CmpMem32Imm8(R9, Gr(p == 1 ? nameof(GifRuntimeState.Path1Count) : nameof(GifRuntimeState.Path2Count)), 0);
                busy.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(R9, Gp(p, nameof(GifPathNative.ExpectingTag)), 0);
                int atTag = x.JnzRel32Placeholder();
                x.CmpMem32Imm8(R9, Gp(p, nameof(GifPathNative.Nloop)), 0);
                busy.Add(x.JnzRel32Placeholder());
                x.PatchRel32(atTag, x.Position);
            }
            var idle = new List<int>();
            if (anyPath)
            {
                // PATH3 busy, unless blocked: ((M3R && !active) || (M3P && !active)), with
                // active = Regs != 0 && (!ExpectingTag || !Eop).
                var p3Busy = new List<int>();
                x.CmpMem32Imm8(R9, Gr(nameof(GifRuntimeState.Path3Count)), 0); p3Busy.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(R9, Gr(nameof(GifRuntimeState.Path3ExpectingTag)), 0);
                idle.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(R9, Gp(3, nameof(GifPathNative.Nloop)), 0);
                idle.Add(x.JzRel32Placeholder());
                x.PatchRel32(x.JmpRel32Placeholder(), x.Position + 0);   // fall into the PATH3 test
                foreach (int j in p3Busy) x.PatchRel32(j, x.Position);
                // active?
                x.CmpMem32Imm8(R9, Gp(3, nameof(GifPathNative.Regs)), 0);
                int inactive = x.JzRel32Placeholder();
                x.CmpMem32Imm8(R9, Gr(nameof(GifRuntimeState.Path3ExpectingTag)), 0);
                busy.Add(x.JzRel32Placeholder());
                x.CmpMem32Imm8(R9, Gr(nameof(GifRuntimeState.Path3Eop)), 0);
                busy.Add(x.JzRel32Placeholder());
                x.PatchRel32(inactive, x.Position);
                x.Mov32(RAX, R9, Gr(nameof(GifRuntimeState.Mode)));
                x.Test32Imm(RAX, 1);
                idle.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(R9, Gr(nameof(GifRuntimeState.Path3MaskedByVif)), 0);
                idle.Add(x.JnzRel32Placeholder());
                busy.Add(x.JmpRel32Placeholder());
            }
            else
            {
                idle.Add(x.JmpRel32Placeholder());
            }
            foreach (int j in busy) x.PatchRel32(j, x.Position);
            x.MovReg32Imm32(R10, 1);
            foreach (int j in idle) x.PatchRel32(j, x.Position);
        }
    }
}
