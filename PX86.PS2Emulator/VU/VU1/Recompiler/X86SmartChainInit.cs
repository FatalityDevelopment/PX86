using PX86;
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.VU.VU1
{
    public static unsafe partial class VU1_JITx86
    {
        // ====================================================================
        //  smartVU's chain image. Built unconditionally, next to the CD chain,
        //  and entered only through the four Smart* entrances on VU1.
        //
        //  Same frame, same bases and the same terminals as the CD chain. What is
        //  different is that a run keeps no per-cycle state:
        //
        //    Generic smart code: R10 counts down to SmartEventLimit.
        //    Exact requested code: R10 stays at the invocation's starting budget and
        //         compile-time cycle bias supplies "now"; budget exhaustion is encoded
        //         in the graph, so there is no per-line SUB/TEST/Jcc debt machinery.
        //    The event limit is the invocation's budget, or the cycle the XGKICK
        //    transfer in flight next has a batch of qwords due -- whichever comes
        //    first. Reaching it lands in SmartEvent, which pays the transfer and
        //    carries on at the resume pointer without leaving the run.
        //    Q, P and the VI backup are countdowns in the runtime state, current
        //    as of SmartAgeCycle; SmartAge brings them up to "now" only at a pair
        //    that reads one. flagCycle is SmartFlagDelta + now, written only
        //    before a pair that stamps or reads a flag.
        //    Leaving stores a resume pointer. The next run continues at that exact
        //    code, with the pipeline state the compiler knew there.
        // ====================================================================
        internal static IntPtr SmartChainEntry;
        internal static IntPtr SmartRoutineTable;

        // Slots past the float constants in the smart routine table.
        internal const int SmartDispatchSlot = Routine.ConstBlock + 48;
        internal const int SmartEventSlot = Routine.ConstBlock + 56;
        internal const int SmartXgkickSlot = Routine.ConstBlock + 64;
        internal const int SmartAgeSlot = Routine.ConstBlock + 72;
        internal const int SmartWaitQSlot = Routine.ConstBlock + 80;
        internal const int SmartWaitPSlot = Routine.ConstBlock + 88;
        internal const int SmartMaterializeSlot = Routine.ConstBlock + 96;
        internal const int SmartToDispatchSlot = Routine.ConstBlock + 104;
        // Broadcast constants after the CLIP table (+112..+175), read as SSE memory operands:
        // FTOI scales 2^4, 2^12, 2^15, ITOF scales 2^-4, 2^-12, 2^-15, then |x| mask, the FTOI
        // saturation limit and the sign bit.
        internal const int SmartConstScale = Routine.ConstBlock + 176;
        internal const int SmartConstAbsMask = Routine.ConstBlock + 272;
        internal const int SmartConstFtoiLimit = Routine.ConstBlock + 288;
        internal const int SmartConstSign = Routine.ConstBlock + 304;
        private const int SmartTableQwords = 8;

        // R10 <- SmartEventLimit - R13, where the event limit is the invocation's
        // budget or the cycle the transfer in flight next has a batch due. The
        // XGKICK credit must already be current to R13.
        private static void EmitSmartSetEvent(X64Emitter x)
        {
            x.Mov64(RAX, Reg.State, St.SmartLimit);
            x.CmpMem32Imm8(Reg.State, St.XgkickEnabled, 0);
            int noTransfer = x.JzRel32Placeholder();
            EmitSmartTransferEvent(x);
            x.PatchRel32(noTransfer, x.Position);
            EmitSmartStoreEvent(x);
        }

        // RAX (a limit) or the cycle the transfer in flight has its next batch due, the earlier.
        private static void EmitSmartTransferEvent(X64Emitter x)
        {
            x.MovReg32Imm32(RCX, VU1.XgkickDrainCreditThreshold);
            x.Sub32(RCX, Reg.State, St.XgkickCycleCredit);
            x.Cmp32Imm(RCX, 1);
            int atLeastOne = x.JgeRel32Placeholder();
            x.MovReg32Imm32(RCX, 1);
            x.PatchRel32(atLeastOne, x.Position);
            x.MovReg64Reg64(RDX, Reg.Cycles);
            x.Add64RegReg(RDX, RCX);
            x.Cmp64RegReg(RDX, RAX);
            int budgetFirst = x.JaeRel32Placeholder();
            x.MovReg64Reg64(RAX, RDX);
            x.PatchRel32(budgetFirst, x.Position);
        }

        // The event limit is RAX: R10 and the flag-ready base follow.
        private static void EmitSmartStoreEvent(X64Emitter x)
        {
            x.MovMem64(Reg.State, St.SmartEventLimit, RAX);
            x.MovReg64Reg64(R10, RAX);
            x.Sub64RegReg(R10, Reg.Cycles);
            x.Add64(RAX, Reg.State, St.SmartFlagDelta);
            x.Add64Imm(RAX, 4);
            x.MovMem64(Reg.State, St.SmartFlagReadyBase, RAX);
        }

        // R13 <- now.
        private static void EmitSmartNow(X64Emitter x)
        {
            x.Mov64(Reg.Cycles, Reg.State, St.SmartEventLimit);
            x.Sub64RegReg(Reg.Cycles, R10);
        }

        // The cached VF registers back to their slots, through the running program's map.
        private static void EmitSmartCacheFlush(X64Emitter x)
        {
            x.Mov64(RDX, Reg.State, St.SmartCacheMap);
            x.Test64RegReg(RDX, RDX);
            int nothingCached = x.JzRel32Placeholder();
            for (int k = 0; k < SmartCacheXmmCount; k++)
            {
                x.Mov64(RCX, RDX, k * 8);
                x.MovdquStore(RCX, 0, (byte)(SmartCacheFirstXmm + k));
            }
            x.PatchRel32(nothingCached, x.Position);
        }

        // XGKICK credit += R13 - SmartXgBase while a transfer is in flight.
        private static void EmitSmartCreditSync(X64Emitter x)
        {
            x.CmpMem32Imm8(Reg.State, St.XgkickEnabled, 0);
            int noTransfer = x.JzRel32Placeholder();
            x.MovReg64Reg64(RAX, Reg.Cycles);
            x.Sub64(RAX, Reg.State, St.SmartXgBase);
            x.Add32MemReg(Reg.State, St.XgkickCycleCredit, RAX);
            x.MovMem64(Reg.State, St.SmartXgBase, Reg.Cycles);
            x.PatchRel32(noTransfer, x.Position);
        }

        private static void BuildSmartChainImage()
        {
            X64Emitter x = AcquireCompileEmitter();

            // ===================== entrances =====================
            // SmartSyncX86 is a real entrance into this image, not a trampoline to
            // SmartRunX86Chain. It performs its own running/re-entrancy gate and debt
            // derivation, then joins the shared smart prologue.
            int syncEntry = x.Position;
            x.MovReg64Imm64(R11, (long)_vu.runState + St.Base);
            x.CmpMem32Imm8(R11, St.Running, 0);
            int syncIdle = x.JzRel32Placeholder();
            x.CmpMem32Imm8(R11, St.InRun, 0);
            int syncBusy = x.JnzRel32Placeholder();
            x.MovReg64Imm64(RAX, 0); int syncEeCountImm = x.Position - 8;
            x.Mov32(RCX, RAX, 0);
            x.Mov32(RDX, R11, St.Count);
            x.Sub32RegReg(RCX, RDX);
            // Clamp signed modular debt, not the unsigned clock values themselves.
            x.MovReg32Imm32(RDX, 0);
            x.Cmp32Imm(RCX, 0);
            x.Cmovl32RegReg(RCX, RDX);
            int syncBudgetReady = x.JmpRel32Placeholder();

            int runEntry = x.Position;
            x.MovReg64Imm64(RAX, 0); int eeCountImm = x.Position - 8;
            x.Mov32(RCX, RAX, 0);
            x.MovReg64Imm64(R11, (long)_vu.runState + St.Base);
            x.Mov32(RDX, R11, St.Count);
            x.Sub32RegReg(RCX, RDX);
            // Clamp signed modular debt, not the unsigned clock values themselves.
            x.MovReg32Imm32(RDX, 0);
            x.Cmp32Imm(RCX, 0);
            x.Cmovl32RegReg(RCX, RDX);
            int budgetReady = x.JmpRel32Placeholder();

            int budgetEntry = x.Position;         // RCX already is an unsigned budget

            int sharedEntry = x.Position;
            x.PatchRel32(syncBudgetReady, sharedEntry);
            x.PatchRel32(budgetReady, sharedEntry);

            EmitPrologue(x);

            // The EE thread's MXCSR is known (JITx86.EeThreadMxcsr, kept by every chain that

            // changes it): STMXCSR stalls ~15 cycles and its result was read back at once.

            x.MovReg64Imm64(RAX, PX86.PS2Emulator.EE.JITx86.EeThreadMxcsrAddress);

            x.Mov32(RAX, RAX, 0);

            x.MovMem32(X64Reg.RSP, MxcsrSaved, RAX);
            // Only the control bits decide: the saved word also carries the sticky
            // exception-status flags (precision is set by nearly every float op), which made
            // this test fail on every entry and every exit paid two serializing LDMXCSRs.
            x.Mov32(RAX, X64Reg.RSP, MxcsrSaved);
            x.And32Imm(RAX, 0xFFC0);
            x.Cmp32Imm(RAX, 0xFFC0);
            int mxcsrAlreadySet = x.JzRel32Placeholder();
            x.MovMem32Imm32(X64Reg.RSP, MxcsrChain, unchecked((int)0xFFC0));
            EmitMxcsr(x, true, MxcsrChain);
            x.MovReg64Imm64(RAX, PX86.PS2Emulator.EE.JITx86.EeThreadMxcsrAddress);
            x.MovMem32Imm32(RAX, 0, unchecked((int)0xFFC0));
            x.PatchRel32(mxcsrAlreadySet, x.Position);

            x.MovReg32Reg32(Reg.Limit, RCX);              // invocation budget for now
            x.MovReg64Imm64(Reg.Vu, (long)_vu.v1registers + Vu.Base);
            x.MovReg64Imm64(Reg.State, (long)_vu.runState + St.Base);

            x.MovdquStore(X64Reg.RSP, Reg.SavedAccXmm, Reg.AccXmm);
            x.MovdquStore(X64Reg.RSP, Reg.SavedQXmm, Reg.QXmm);
            x.MovdquStore(X64Reg.RSP, Reg.SavedIXmm, Reg.IXmm);
            x.MovdquLoad(Reg.AccXmm, Reg.Vu, Vu.ACC);
            x.Mov32(Reg.Cycles, Reg.State, St.Count);
            x.MovMem32Imm32(Reg.State, St.CyclesRan, 0);
            x.MovMem32(Reg.State, St.CycleLimit, Reg.Limit);   // unsigned invocation budget
            x.Add32RegReg(Reg.Limit, Reg.Cycles);              // transient wrapping COUNT target
            x.MovReg64Imm64(Reg.Cache, CacheBase.ToInt64());
            x.MovReg64Imm64(Reg.Data, DataBase.ToInt64());
            x.MovReg64Imm64(Reg.Routines, 0); int routineTableImm = x.Position - 8;
            x.MovReg64Imm64(Reg.Exit, 0); int exitImm = x.Position - 8;

            x.MovMem32Imm32(Reg.State, St.ExitReason, (int)ExitReason.BudgetExpired);

            x.CmpMem32Imm8(Reg.State, St.InRun, 0);
            int reentered = x.JnzRel32Placeholder();
            x.MovMem32Imm32(Reg.State, St.InRun, 1);

            // SmartVU1 uses XMM7-XMM15 for hot VF residency. XMM7/XMM8 are already
            // saved in the chain frame (the old Q/I mirror slots), while XMM9-XMM15 use
            // RuntimeState.SmartSavedXmm. Do not extend that seven-slot state area: it is
            // intentionally packed immediately before the smart VI/flag state.
            for (int k = 0; k < SmartCacheXmmCount; k++)
            {
                int xmm = SmartCacheFirstXmm + k;
                if (xmm >= 9)
                    x.MovdquStore(Reg.State, St.SmartSavedXmm + (xmm - 9) * 16, (byte)xmm);
            }
            // Nothing is cached until a program entry loads its registers and its map.
            x.MovMem64Imm32(Reg.State, St.SmartCacheMap, 0);

            {
                PX86.PS2Emulator.VU.VU0.VU0 vu0 = PX86.PS2Emulator.VU.VU0.VU0.instance;
                if (vu0 != null && vu0.v0registers != null)
                {
                    x.MovReg64Imm64(R11, (long)&vu0.v0registers->vu1Control);
                    x.Mov32(RAX, R11, 0);
                    x.Cmp32Imm(RAX, 0);
                    int noRequest = x.JzRel32Placeholder();

                    x.Test32Imm(RAX, 1);
                    int startRequested = x.JnzRel32Placeholder();

                    x.Test32Imm(RAX, 2);
                    int nothingToReset = x.JzRel32Placeholder();
                    x.MovMem32Imm32(Reg.State, St.Running, 0);
                    x.MovMem32Imm32(Reg.State, St.Stalled, 0);
                    x.MovMem32Imm32(Reg.State, St.WaitForQ, 0);
                    x.MovMem32Imm32(Reg.State, St.WaitForP, 0);
                    x.MovMem64Imm32(Reg.State, St.SmartResume, 0);
                    x.PxorXmm(0, 0);
                    x.MovdquStore(Reg.Vu, Vu.FmacPipe, 0);
                    x.AndMem32Imm32(Reg.Vu, Vu.VPU_STAT, unchecked((int)~0xFF00u));
                    x.MovReg64Imm64(R10, (long)&vu0.v0registers->VPU_STAT);
                    x.LockAndMem32Imm32(R10, 0, unchecked((int)~0xFF00u));
                    x.MovReg64Imm64(R10, (long)&vu0.v0registers->FBRST);
                    x.LockAndMem32Imm32(R10, 0, unchecked((int)~0xFF00u));
                    x.And32Imm(RAX, ~2);
                    x.MovMem32(R11, 0, RAX);
                    x.PatchRel32(nothingToReset, x.Position);
                    int resetDone = x.JmpRel32Placeholder();

                    x.PatchRel32(startRequested, x.Position);
                    EmitCallRoutine(x, Routine.ApplyVu0Control);
                    x.Mov32(Reg.Cycles, Reg.State, St.Count);
                    x.MovMem32Imm32(Reg.State, St.CyclesRan, 0);
                    x.MovReg32Reg32(RAX, Reg.Limit);
                    x.Sub32RegReg(RAX, Reg.Cycles);
                    x.MovMem32(Reg.State, St.CycleLimit, RAX);

                    x.PatchRel32(resetDone, x.Position);
                    x.PatchRel32(noRequest, x.Position);
                }
            }

            // ---- the run's clock ----
            // CycleLimit is the unsigned invocation budget. SmartLimit is only an
            // internal 64-bit unwrapped deadline for this one native invocation.
            x.Mov32(RAX, Reg.State, St.CycleLimit);
            x.Add64RegReg(RAX, Reg.Cycles);
            x.MovMem64(Reg.State, St.SmartLimit, RAX);
            x.Mov64(RAX, Reg.Vu, Vu.FlagCycle);
            x.Sub64RegReg(RAX, Reg.Cycles);
            x.MovMem64(Reg.State, St.SmartFlagDelta, RAX);
            x.MovMem64(Reg.State, St.SmartAgeCycle, Reg.Cycles);
            // The VI backup countdown becomes the cycle it expires at.
            x.Mov32(RAX, Reg.State, St.VIBackupCycles);
            x.Add64RegReg(RAX, Reg.Cycles);
            x.MovMem64(Reg.State, St.SmartViExpire, RAX);

            // ===================== dispatch =====================
            // R13 is "now" on every way in, and the XGKICK credit is current to it.
            int dispatch = x.Position;
            x.Mov64(RAX, Reg.State, St.SmartLimit);
            x.Cmp64RegReg(Reg.Cycles, RAX);
            int noBudget = x.JaeRel32Placeholder();
            x.CmpMem32Imm8(Reg.State, St.Running, 0);
            int notRunning = x.JzRel32Placeholder();
            x.CmpMem32Imm8(Reg.State, St.Stalled, 0);
            int stalled = x.JnzRel32Placeholder();

            x.MovMem32Imm32(Reg.State, St.BranchDelaySlotActive, 0);

            x.CmpMem32Imm8(Reg.State, St.XgkickEnabled, 0);
            int noCreditBase = x.JzRel32Placeholder();
            x.MovMem64(Reg.State, St.SmartXgBase, Reg.Cycles);
            x.PatchRel32(noCreditBase, x.Position);
            EmitSmartSetEvent(x);

            // Where the last run left off, exactly.
            x.Mov64(RAX, Reg.State, St.SmartResume);
            x.Test64RegReg(RAX, RAX);
            int noResume = x.JzRel32Placeholder();
            x.MovMem64Imm32(Reg.State, St.SmartResume, 0);
            x.JmpReg(RAX);
            x.PatchRel32(noResume, x.Position);

            x.Mov32(RAX, Reg.Vu, Vu.Position);
            x.Shr32Imm(RAX, 1);
            x.And32Imm(RAX, PairIndexMask);
            x.MovMem32(Reg.Vu, Vu.TPC, RAX);

            // Not resuming: the pair's entry, straight off this image's table.
            x.Mov64(R11, Reg.State, St.SmartCache);
            x.Test64RegReg(R11, R11);
            int noTable = x.JzRel32Placeholder();
            // VU1 SmartVU_CacheEntry is 32 bytes, Entry at +0.
            x.MovReg64Reg64(R8, RAX);
            x.Shl64Imm(R8, 5);
            x.Add64RegReg(R11, R8);
            x.Mov64(R11, R11, 0);
            x.Test64RegReg(R11, R11);
            int notCompiled = x.JzRel32Placeholder();
            x.JmpReg(R11);

            // Not compiled under this image yet, or the image is not resolved yet (a
            // savestate resumed mid-program): compile everything reachable from this
            // pair as one image, then dispatch again. Zero back means there was nothing
            // to compile against and the program stops, as an unpublished slot does.
            x.PatchRel32(noTable, x.Position);
            x.PatchRel32(notCompiled, x.Position);
            x.MovReg64Imm64(R11, (long)(delegate* unmanaged[Cdecl]<int>)&NativeSmartCompile);
            x.CallReg(R11);
            x.Cmp32Imm(RAX, 0);
            x.PatchRel32(x.JnzRel32Placeholder(), dispatch);

            // ===================== terminal blocks =====================
            int stopBlock = x.Position;
            x.MovMem32Imm32(Reg.State, St.Running, 0);
            x.MovMem32Imm32(Reg.State, St.ExitReason, (int)ExitReason.Stopped);
            x.MovMem64Imm32(Reg.State, St.SmartResume, 0);
            // The stop's own cycle, for VIF: what this invocation ran up to here, the
            // exit block's formula (start = target - budget).
            x.MovReg32Reg32(RAX, Reg.Cycles);
            x.Sub32RegReg(RAX, Reg.Limit);
            x.Add32(RAX, Reg.State, St.CycleLimit);
            x.MovMem32(Reg.State, St.CyclesRan, RAX);
            EmitCallRoutine(x, Routine.ManagedFinish);
            int stopToExit = x.JmpRel32Placeholder();

            int xgkickBlock = x.Position;
            x.MovMem32Imm32(Reg.State, St.ExitReason, (int)ExitReason.XGKick);
            x.SubRspImm32(8);
            EmitCallRoutine(x, Routine.XgkickDrain);
            x.AddRspImm32(8);
            x.Cmp32Imm(RAX, 0);
            int xgkickToExit = x.JzRel32Placeholder();
            // R14 is nonvolatile and still holds the invocation's transient COUNT target.
            x.MovMem32Imm32(Reg.State, St.ExitReason, (int)ExitReason.BudgetExpired);
            int xgkickToDispatch = x.JmpRel32Placeholder();

            int interruptBlock = x.Position;
            x.MovMem32Imm32(Reg.State, St.Running, 0);
            x.MovMem32Imm32(Reg.State, St.ExitReason, (int)ExitReason.Interrupt);
            x.MovMem64Imm32(Reg.State, St.SmartResume, 0);
            // The stop's own cycle, for VIF: what this invocation ran up to here, the
            // exit block's formula (start = target - budget).
            x.MovReg32Reg32(RAX, Reg.Cycles);
            x.Sub32RegReg(RAX, Reg.Limit);
            x.Add32(RAX, Reg.State, St.CycleLimit);
            x.MovMem32(Reg.State, St.CyclesRan, RAX);
            EmitCallRoutine(x, Routine.ManagedInterrupt);
            int interruptToExit = x.JmpRel32Placeholder();

            // ===================== exit =====================
            int exitBlock = x.Position;
            x.PatchRel32(noBudget, exitBlock);
            x.PatchRel32(stalled, exitBlock);
            x.PatchRel32(stopToExit, exitBlock);
            x.PatchRel32(xgkickToExit, exitBlock);
            x.PatchRel32(interruptToExit, exitBlock);
            x.PatchRel32(notRunning, exitBlock);
            x.PatchRel32(xgkickToDispatch, dispatch);

            x.CmpMem32Imm8(Reg.State, St.XgkickDrainDue, 0);
            x.PatchRel32(x.JnzRel32Placeholder(), xgkickBlock);

            x.MovMem32Imm32(Reg.State, St.InRun, 0);
            // Preserve the actual VU1 clock on an early return while still Running.
            // Only a stopped program levels to the requested target.
            x.CmpMem32Imm8(Reg.State, St.Running, 0);
            int keepActualCount = x.JnzRel32Placeholder();
            x.MovMem32(Reg.State, St.Count, Reg.Limit);
            int countDone = x.JmpRel32Placeholder();
            x.PatchRel32(keepActualCount, x.Position);
            x.MovMem32(Reg.State, St.Count, Reg.Cycles);
            x.PatchRel32(countDone, x.Position);

            x.MovReg32Reg32(RAX, Reg.Cycles);
            x.Sub32RegReg(RAX, Reg.Limit);
            x.Add32(RAX, Reg.State, St.CycleLimit);
            x.MovMem32(Reg.State, St.CyclesRan, RAX);

            for (int k = 0; k < SmartCacheXmmCount; k++)
            {
                int xmm = SmartCacheFirstXmm + k;
                if (xmm >= 9)
                    x.MovdquLoad((byte)xmm, Reg.State, St.SmartSavedXmm + (xmm - 9) * 16);
            }

            int teardown = x.Position;
            x.Mov32(RDX, X64Reg.RSP, MxcsrSaved);
            x.And32Imm(RDX, 0xFFC0);
            x.Cmp32Imm(RDX, 0xFFC0);
            int mxcsrUnchanged = x.JzRel32Placeholder();
            EmitMxcsr(x, true, MxcsrSaved);
            x.Mov32(RDX, X64Reg.RSP, MxcsrSaved);
            x.MovReg64Imm64(R11, PX86.PS2Emulator.EE.JITx86.EeThreadMxcsrAddress);
            x.MovMem32(R11, 0, RDX);
            x.PatchRel32(mxcsrUnchanged, x.Position);
            x.MovdquLoad(Reg.AccXmm, X64Reg.RSP, Reg.SavedAccXmm);
            x.MovdquLoad(Reg.QXmm, X64Reg.RSP, Reg.SavedQXmm);
            x.MovdquLoad(Reg.IXmm, X64Reg.RSP, Reg.SavedIXmm);
            x.AddRspImm32(Reg.FrameBytes);
            for (int i = Reg.Preserved.Length - 1; i >= 0; i--)
                x.Pop(Reg.Preserved[i]);
            x.Ret();

            x.PatchRel32(reentered, x.Position);
            x.Xor32RegReg(RAX, RAX);
            x.PatchRel32(x.JmpRel32Placeholder(), teardown);

            int syncIdleReturn = x.Position;
            x.PatchRel32(syncIdle, syncIdleReturn);
            x.PatchRel32(syncBusy, syncIdleReturn);
            x.Xor32RegReg(RAX, RAX);
            x.Ret();

            // ===================== smartVU routines =====================

            // SmartEvent -- jumped to when R10 reaches zero, RAX = where to continue.
            // Pays the transfer in flight, then either carries on or leaves.
            // RAX = where a later run resumes (through the reload), RDX = where this run
            // carries on directly with its registers intact, or 0 to carry on through the
            // reload as well -- which then needs the registers flushed first.
            int smartEvent = x.Position;
            x.MovMem64(Reg.State, St.SmartResume, RAX);
            x.MovMem64(Reg.State, St.SmartCarryOn, RDX);
            x.Test64RegReg(RDX, RDX);
            int eventDirect = x.JnzRel32Placeholder();
            EmitSmartCacheFlush(x);
            x.PatchRel32(eventDirect, x.Position);
            EmitSmartNow(x);
            EmitSmartCreditSync(x);
            x.CmpMem32Imm8(Reg.State, St.XgkickEnabled, 0);
            int eventNoTransfer = x.JzRel32Placeholder();
            x.CmpMem32Imm8(Reg.State, St.XgkickCycleCredit, VU1.XgkickDrainCreditThreshold);
            int eventNotDue = x.JlRel32Placeholder();
            x.SubRspImm32(8);
            EmitCallRoutine(x, Routine.XgkickDrain);
            x.AddRspImm32(8);
            x.MovMem64(Reg.State, St.SmartXgBase, Reg.Cycles);
            x.Cmp32Imm(RAX, 0);
            int eventGifFull = x.JzRel32Placeholder();
            x.PatchRel32(eventNoTransfer, x.Position);
            x.PatchRel32(eventNotDue, x.Position);
            x.Cmp64(Reg.Cycles, Reg.State, St.SmartLimit);
            int eventBudgetSpent = x.JaeRel32Placeholder();
            EmitSmartSetEvent(x);
            x.Mov64(RAX, Reg.State, St.SmartCarryOn);
            x.Test64RegReg(RAX, RAX);
            x.Mov64(RCX, Reg.State, St.SmartResume);
            x.Cmove64RegReg(RAX, RCX);
            x.MovMem64Imm32(Reg.State, St.SmartResume, 0);
            x.JmpReg(RAX);

            // SmartXgkick -- an XGKICK pair just retired, RAX = where to continue. The
            // drain arms it (the GIF flush of whatever it supersedes, plus the arming
            // cycle's credit) and hands over whatever is already due.
            int smartXgkick = x.Position;
            x.MovMem64(Reg.State, St.SmartResume, RAX);
            x.MovMem64(Reg.State, St.SmartCarryOn, RDX);
            x.Test64RegReg(RDX, RDX);
            int kickDirect = x.JnzRel32Placeholder();
            EmitSmartCacheFlush(x);
            x.PatchRel32(kickDirect, x.Position);
            EmitSmartNow(x);
            EmitSmartCreditSync(x);
            x.SubRspImm32(8);
            EmitCallRoutine(x, Routine.XgkickDrain);
            x.AddRspImm32(8);
            x.MovMem64(Reg.State, St.SmartXgBase, Reg.Cycles);
            x.Cmp32Imm(RAX, 0);
            int kickGifFull = x.JzRel32Placeholder();
            x.Cmp64(Reg.Cycles, Reg.State, St.SmartLimit);
            int kickBudgetSpent = x.JaeRel32Placeholder();
            EmitSmartSetEvent(x);
            x.Mov64(RAX, Reg.State, St.SmartCarryOn);
            x.Test64RegReg(RAX, RAX);
            x.Mov64(RCX, Reg.State, St.SmartResume);
            x.Cmove64RegReg(RAX, RCX);
            x.MovMem64Imm32(Reg.State, St.SmartResume, 0);
            x.JmpReg(RAX);

            // Shared leave: the GIF would not take the qword, or the budget is spent.
            // The resume pointer stays for the next run.
            int gifFull = x.Position;
            x.PatchRel32(eventGifFull, gifFull);
            x.PatchRel32(kickGifFull, gifFull);
            x.MovMem32Imm32(Reg.State, St.ExitReason, (int)ExitReason.XGKick);
            int leave = x.Position;
            x.PatchRel32(eventBudgetSpent, leave);
            x.PatchRel32(kickBudgetSpent, leave);
            EmitCallRoutine(x, SmartMaterializeSlot);
            x.JmpReg(Reg.Exit);

            // SmartToDispatch -- a jump whose destination only dispatch can resolve
            // (a computed target, or a pair outside this image). Position is set.
            // Dispatch can leave the run from here, so everything is brought up to now
            // first -- all of it is idempotent if the run carries on instead.
            int smartToDispatch = x.Position;
            EmitSmartNow(x);
            EmitCallRoutine(x, SmartMaterializeSlot);
            x.PatchRel32(x.JmpRel32Placeholder(), dispatch);

            // SmartMaterialize -- R13 = now. Everything outside smartVU reads the
            // pipeline countdowns, flagCycle and the credit from memory, so they are
            // brought up to now before anything else looks.
            int smartMaterialize = x.Position;
            EmitSmartCacheFlush(x);
            // Q/P are idle for the overwhelming majority of transform code. Do not pay
            // a native CALL/RET plus SmartAge's own age arithmetic every time a smart
            // program materializes if there is literally no pipeline result to age.
            x.Mov32(RAX, Reg.State, St.QBusy);
            x.Or32(RAX, Reg.State, St.PBusy);
            int materializePipesIdle = x.JzRel32Placeholder();
            x.MovReg64Reg64(RCX, Reg.Cycles);
            EmitCallRoutine(x, SmartAgeSlot);
            x.PatchRel32(materializePipesIdle, x.Position);
            // VIBackupCycles = max(0, SmartViExpire - now). SmartVU's local
            // timeline is unsigned; compare before subtracting so an expired window
            // cannot underflow into a huge positive distance.
            x.Mov64(RAX, Reg.State, St.SmartViExpire);
            x.Cmp64RegReg(RAX, Reg.Cycles);
            int viExpired = x.JbeRel32Placeholder();
            x.Sub64RegReg(RAX, Reg.Cycles);
            int viDone = x.JmpRel32Placeholder();
            x.PatchRel32(viExpired, x.Position);
            x.Xor32RegReg(RAX, RAX);
            x.PatchRel32(viDone, x.Position);
            x.MovMem32(Reg.State, St.VIBackupCycles, RAX);
            x.Mov64(RAX, Reg.State, St.SmartFlagDelta);
            x.Add64RegReg(RAX, Reg.Cycles);
            x.MovMem64(Reg.Vu, Vu.FlagCycle, RAX);
            EmitSmartCreditSync(x);
            // ACC remains register-resident. Smart I is published by each I-bit pair,
            // because XMM8 is now an additional hot VF cache register.
            x.MovdquStore(Reg.Vu, Vu.ACC, Reg.AccXmm);
            x.Ret();

            // SmartAge -- RCX = the cycle to bring Q and P up to (the VI backup is an
            // absolute cycle inside a run, SmartViExpire, and never needs aging). A Q
            // result whose countdown finishes inside the gap is published exactly as
            // the per-cycle routine publishes it.
            int smartAge = x.Position;
            x.Cmp64(RCX, Reg.State, St.SmartAgeCycle);
            int ageNothing = x.JbeRel32Placeholder();
            x.MovReg64Reg64(RAX, RCX);
            x.Sub64(RAX, Reg.State, St.SmartAgeCycle);
            x.MovMem64(Reg.State, St.SmartAgeCycle, RCX);
            x.Cmp64Imm(RAX, 0x7FFFFFFF);
            int ageFits = x.JbeRel32Placeholder();
            x.MovReg32Imm32(RAX, 0x7FFFFFFF);
            x.PatchRel32(ageFits, x.Position);

            x.Mov32(RDX, Reg.State, St.QBusy);
            x.Cmp32Imm(RDX, 0);
            int ageNoQ = x.JleRel32Placeholder();
            x.Cmp32RegReg(RDX, RAX);
            int ageQStill = x.JgRel32Placeholder();
            x.MovMem32Imm32(Reg.State, St.QBusy, 0);
            x.CmpMem32Imm8(Reg.State, St.PendingQValid, 0);
            int ageNoPending = x.JzRel32Placeholder();
            x.Push(RAX);
            EmitCallRoutine(x, Routine.CommitQ);
            x.Pop(RAX);
            x.PatchRel32(ageNoPending, x.Position);
            int ageQDone = x.JmpRel32Placeholder();
            x.PatchRel32(ageQStill, x.Position);
            x.Sub32RegReg(RDX, RAX);
            x.MovMem32(Reg.State, St.QBusy, RDX);
            x.PatchRel32(ageNoQ, x.Position);
            x.PatchRel32(ageQDone, x.Position);

            x.Mov32(RDX, Reg.State, St.PBusy);
            x.Cmp32Imm(RDX, 0);
            int ageNoP = x.JleRel32Placeholder();
            x.Sub32RegReg(RDX, RAX);
            int agePStill = x.JgRel32Placeholder();
            x.Xor32RegReg(RDX, RDX);
            x.PatchRel32(agePStill, x.Position);
            x.MovMem32(Reg.State, St.PBusy, RDX);
            x.PatchRel32(ageNoP, x.Position);

            x.PatchRel32(ageNothing, x.Position);
            x.Ret();

            // SmartWaitQ / SmartWaitP -- RCX = the cycle at which this pair would
            // reach its Q/P interlock. RDX is the maximum additional wait which can be
            // paid before SmartLimit, or -1 for an unchecked internal/legacy caller.
            //
            // IMPORTANT: probe first. If the effective wait is larger than RDX, return
            // -1 WITHOUT aging Q/P or SmartAgeCycle. The generic compiler then leaves at
            // the current pair and retries it on the next scheduler invocation. This is
            // what keeps a single FDIV/EFU/WAITQ/WAITP pair from crossing the requested
            // synchronization deadline after the per-pair retire fix.
            //
            // On success, age once to (now + effective wait) and return that wait in RAX.
            int smartWaitQ = x.Position;
            x.Mov32(RAX, Reg.State, St.QBusy);
            x.Cmp32Imm(RAX, 0);
            int waitQNoBusy = x.JleRel32Placeholder();

            // R8 = elapsed since Q/P were last materialized. Compute the Q countdown as
            // it would look at RCX without mutating runtime state yet.
            x.MovReg64Reg64(R8, RCX);
            x.Cmp64(R8, Reg.State, St.SmartAgeCycle);
            int waitQNoElapsed = x.JbeRel32Placeholder();
            x.Sub64(R8, Reg.State, St.SmartAgeCycle);
            x.Cmp64Imm(R8, 0x7FFFFFFF);
            int waitQElapsedFits = x.JbeRel32Placeholder();
            x.Xor32RegReg(RAX, RAX);          // any live Q countdown is <= int.MaxValue
            int waitQHaveEffective = x.JmpRel32Placeholder();
            x.PatchRel32(waitQElapsedFits, x.Position);
            x.Cmp32RegReg(RAX, R8);
            int waitQStillBusy = x.JgRel32Placeholder();
            x.Xor32RegReg(RAX, RAX);
            int waitQAfterSubtract = x.JmpRel32Placeholder();
            x.PatchRel32(waitQStillBusy, x.Position);
            x.Sub32RegReg(RAX, R8);
            x.PatchRel32(waitQAfterSubtract, x.Position);
            x.PatchRel32(waitQNoElapsed, x.Position);
            x.PatchRel32(waitQHaveEffective, x.Position);

            x.Cmp64Imm(RDX, -1);
            int waitQUnlimited = x.JeRel32Placeholder();
            x.Cmp64RegReg(RAX, RDX);
            int waitQDenied = x.JaRel32Placeholder();
            x.PatchRel32(waitQUnlimited, x.Position);
            x.Add64RegReg(RCX, RAX);
            x.Push(RAX);
            EmitCallRoutine(x, SmartAgeSlot);
            x.Pop(RAX);
            x.Ret();

            x.PatchRel32(waitQNoBusy, x.Position);
            x.Xor32RegReg(RAX, RAX);
            x.Push(RAX);
            EmitCallRoutine(x, SmartAgeSlot); // still age the OTHER pipe to RCX
            x.Pop(RAX);
            x.Ret();

            x.PatchRel32(waitQDenied, x.Position);
            x.MovReg64Imm64(RAX, -1);
            x.Ret();

            int smartWaitP = x.Position;
            x.Mov32(RAX, Reg.State, St.PBusy);
            x.Cmp32Imm(RAX, 0);
            int waitPNoBusy = x.JleRel32Placeholder();

            // Same probe for the EFU/P countdown.
            x.MovReg64Reg64(R8, RCX);
            x.Cmp64(R8, Reg.State, St.SmartAgeCycle);
            int waitPNoElapsed = x.JbeRel32Placeholder();
            x.Sub64(R8, Reg.State, St.SmartAgeCycle);
            x.Cmp64Imm(R8, 0x7FFFFFFF);
            int waitPElapsedFits = x.JbeRel32Placeholder();
            x.Xor32RegReg(RAX, RAX);
            int waitPHaveEffective = x.JmpRel32Placeholder();
            x.PatchRel32(waitPElapsedFits, x.Position);
            x.Cmp32RegReg(RAX, R8);
            int waitPStillBusy = x.JgRel32Placeholder();
            x.Xor32RegReg(RAX, RAX);
            int waitPAfterSubtract = x.JmpRel32Placeholder();
            x.PatchRel32(waitPStillBusy, x.Position);
            x.Sub32RegReg(RAX, R8);
            x.PatchRel32(waitPAfterSubtract, x.Position);
            x.PatchRel32(waitPNoElapsed, x.Position);
            x.PatchRel32(waitPHaveEffective, x.Position);

            x.Cmp64Imm(RDX, -1);
            int waitPUnlimited = x.JeRel32Placeholder();
            x.Cmp64RegReg(RAX, RDX);
            int waitPDenied = x.JaRel32Placeholder();
            x.PatchRel32(waitPUnlimited, x.Position);
            x.Add64RegReg(RCX, RAX);
            x.Push(RAX);
            EmitCallRoutine(x, SmartAgeSlot);
            x.Pop(RAX);
            x.Ret();

            x.PatchRel32(waitPNoBusy, x.Position);
            x.Xor32RegReg(RAX, RAX);
            x.Push(RAX);
            EmitCallRoutine(x, SmartAgeSlot);
            x.Pop(RAX);
            x.Ret();

            x.PatchRel32(waitPDenied, x.Position);
            x.MovReg64Imm64(RAX, -1);
            x.Ret();

            // ===================== shared helpers =====================
            int commitQ = x.Position;
            EmitCommitQRoutine(x, false);

            int xgkickDrain = x.Position;
            EmitXgkickDrain(x);

            int finishEntry = x.Position;
            EmitFinishRoutine(x, out int finishTargetImm);

            // ===================== routine table =====================
            while ((x.Position & 15) != 0) x.Code.Add(0xCC);
            int table = x.Position;
            for (int slot = 0; slot < Routine.Slots; slot += 8) x.Code.AddI64(0);
            for (int pad = Routine.Slots; pad < Routine.ConstBlock; pad += 8) x.Code.AddI64(0);

            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0x7F7FFFFF);
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(unchecked((int)0xFF7FFFFFu));
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0x00800000);
            for (int slot = 0; slot < SmartTableQwords; slot++) x.Code.AddI64(0);

            // CLIP interleave: index = (lanes over +|W|) | (lanes under -|W|) << 3, value =
            // the six CLIP bits +x -x +y -y +z -z.
            for (int index = 0; index < 64; index++)
            {
                int over = index & 7;
                int under = index >> 3;
                int bits = 0;
                for (int lane = 0; lane < 3; lane++)
                    bits |= (((over >> lane) & 1) << (lane * 2)) | (((under >> lane) & 1) << (lane * 2 + 1));
                x.Code.Add((byte)bits);
            }
            {
                uint[] broadcast =
                {
                    0x41800000u, 0x45800000u, 0x47000000u,
                    0x3D800000u, 0x39800000u, 0x38000000u,
                    0x7FFFFFFFu, 0x4EFFFFFFu, 0x80000000u,
                };
                for (int c = 0; c < broadcast.Length; c++)
                    for (int lane = 0; lane < 4; lane++)
                        x.Code.AddI32(unchecked((int)broadcast[c]));
            }
            // ConstAlign: the FMAC adder alignment vectors.
            for (int at = x.Position - table; at < Routine.ConstAlign; at += 4) x.Code.AddI32(0);
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0x7F800000);
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0x0C000000);
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(unchecked((int)0xBF800000u));
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0);
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0x0B800000);   // +64: 23 << 23 (AlignAddendsAvx)

            IntPtr baseAddress = JITx86ExecutableMemory.Allocate(x, x.Position);
            JITx86ExecutableMemory.NameRegionLabels(baseAddress, "smartVU1 chain",
                ["syncEntry", "runEntry", "budgetEntry", "sharedEntry", "dispatch", "stopBlock", "xgkickBlock",
                 "interruptBlock", "exitBlock", "teardown", "syncIdleReturn", "smartEvent", "smartXgkick", "gifFull",
                 "leave", "smartToDispatch", "smartMaterialize", "smartAge", "smartWaitQ", "smartWaitP", "commitQ",
                 "xgkickDrain", "finishEntry", "table"],
                [syncEntry, runEntry, budgetEntry, sharedEntry, dispatch, stopBlock, xgkickBlock,
                 interruptBlock, exitBlock, teardown, syncIdleReturn, smartEvent, smartXgkick, gifFull,
                 leave, smartToDispatch, smartMaterialize, smartAge, smartWaitQ, smartWaitP, commitQ,
                 xgkickDrain, finishEntry, table]);

            SmartChainEntry = baseAddress + runEntry;
            SmartRoutineTable = baseAddress + table;

            *(long*)(baseAddress + routineTableImm) = baseAddress + table;
            *(long*)(baseAddress + exitImm) = baseAddress + exitBlock;
            *(long*)(baseAddress + table + Routine.FinishProgram) = baseAddress + stopBlock;
            *(long*)(baseAddress + table + Routine.CommitQ) = baseAddress + commitQ;
            *(long*)(baseAddress + table + Routine.Xgkick) = baseAddress + xgkickBlock;
            *(long*)(baseAddress + table + Routine.Interrupt) = baseAddress + interruptBlock;
            *(long*)(baseAddress + table + Routine.ApplyVu0Control) = (long)(delegate* unmanaged[Cdecl]<void>)&NativeApplyVu0Control;
            *(long*)(baseAddress + table + Routine.ManagedFinish) = (long)(delegate* unmanaged[Cdecl]<void>)&NativeFinishProgram;
            *(long*)(baseAddress + table + Routine.ManagedXgkick) = (long)(delegate* unmanaged[Cdecl]<int>)&NativeXgkick;
            *(long*)(baseAddress + table + Routine.ManagedInterrupt) = (long)(delegate* unmanaged[Cdecl]<void>)&NativeRaiseInterrupt;
            *(long*)(baseAddress + table + Routine.ManagedXgkickArm) = (long)(delegate* unmanaged[Cdecl]<void>)&NativeXgkickArm;
            *(long*)(baseAddress + table + Routine.ManagedXgkickPublish) = XgkickPublishEntry;
            *(long*)(baseAddress + table + Routine.XgkickDrain) = baseAddress + xgkickDrain;
            *(long*)(baseAddress + table + SmartDispatchSlot) = baseAddress + dispatch;
            *(long*)(baseAddress + table + SmartEventSlot) = baseAddress + smartEvent;
            *(long*)(baseAddress + table + SmartXgkickSlot) = baseAddress + smartXgkick;
            *(long*)(baseAddress + table + SmartAgeSlot) = baseAddress + smartAge;
            *(long*)(baseAddress + table + SmartWaitQSlot) = baseAddress + smartWaitQ;
            *(long*)(baseAddress + table + SmartWaitPSlot) = baseAddress + smartWaitP;
            *(long*)(baseAddress + table + SmartMaterializeSlot) = baseAddress + smartMaterialize;
            *(long*)(baseAddress + table + SmartToDispatchSlot) = baseAddress + smartToDispatch;

            *(long*)(baseAddress + syncEeCountImm) = EeSyncCounterAddress();
            *(long*)(baseAddress + eeCountImm) = EeSyncCounterAddress();
            *(long*)(baseAddress + finishTargetImm) = baseAddress + budgetEntry;

            _vu.SmartRunX86Chain = (delegate* unmanaged<int>)(baseAddress + runEntry);
            _vu.SmartRunX86Pairs = (delegate* unmanaged<uint, int>)(baseAddress + budgetEntry);
            _vu.SmartSyncX86 = (delegate* unmanaged<int>)(baseAddress + syncEntry);
            _vu.SmartFinishX86 = (delegate* unmanaged<int>)(baseAddress + finishEntry);
        }

        // Reached from the smart chain's dispatch when the pair at Position has no
        // entry in the current image's table. Resolves the image if VU1 has none
        // selected (a savestate resumed mid-program), compiles from this pair, and
        // reports whether there is now an entry to dispatch into.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static long NativeSmartCompileRequestedCarry(int pair, int requested, int remainingCost)
        {
            if (requested <= 0 || requested > SmartRequestedMaxBudget || remainingCost <= 0)
                return 0;

            VU1 vu = _vu;
            VU1.SmartVU_CacheEntry* table = vu.SmartVU_Cache;
            if (table == null)
                return 0;
            pair &= PairIndexMask;
            if (table[pair].Entry == IntPtr.Zero)
                CompileSmartProgram(table, pair);
            int delaySource = vu.runState->BranchPending != 0 ? ((pair - 1) & PairIndexMask) : -1;
            IntPtr entry = CompileSmartRequestedCarry(table, pair, requested, remainingCost, delaySource);
            return (long)entry;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static long NativeSmartCompileRequested(int pair, int requested)
        {
            if ((uint)requested > SmartRequestedMaxBudget || requested <= 0)
                return 0;

            VU1 vu = _vu;
            VU1.SmartVU_CacheEntry* table = vu.SmartVU_Cache;
            if (table == null)
            {
                PX86.PS2Emulator.HWController.Vif vif = PX86.PS2Emulator.HWController.Vif.instance;
                if (vif == null)
                    return 0;
                table = (VU1.SmartVU_CacheEntry*)PX86.PS2Emulator.HWController.Vif
                    .GetVu1MicroProgramCache(vu).SmartVuProgramStart(vu.CodeMem);
                vu.SmartVU_Cache = table;
            }

            pair &= PairIndexMask;
            if (table[pair].Entry == IntPtr.Zero)
                CompileSmartProgram(table, pair);

            IntPtr entry = CompileSmartRequested(table, pair, requested);
            return (long)entry;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NativeSmartCompile()
        {
            VU1 vu = _vu;
            VU1.SmartVU_CacheEntry* table = vu.SmartVU_Cache;
            if (table == null)
            {
                PX86.PS2Emulator.HWController.Vif vif = PX86.PS2Emulator.HWController.Vif.instance;
                if (vif == null)
                    return 0;
                table = (VU1.SmartVU_CacheEntry*)PX86.PS2Emulator.HWController.Vif
                    .GetVu1MicroProgramCache(vu).SmartVuProgramStart(vu.CodeMem);
                vu.SmartVU_Cache = table;
            }

            int pair = (int)((vu.v1registers->position >> 1) & PairIndexMask);
            if (table[pair].Entry == IntPtr.Zero)
            {
                CompileSmartProgram(table, pair);
            }
            return table[pair].Entry != IntPtr.Zero ? 1 : 0;
        }
    }
}
