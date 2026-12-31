using PX86;
using System;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.VU.VU1
{
    public static unsafe partial class VU1_JITx86
    {
        // ====================================================================
        //  The chain image: entry block, exit block, the terminal blocks, and
        //  the shared helpers.
        //
        //  Helpers reached only from inside the chain obey the chain ABI: their
        //  bases are already live in RBX/RSI/R10, so a call costs a CALL and a
        //  RET and nothing else. Only the entry points something outside native
        //  code calls -- RunX86Chain and SyncX86 -- are built to the Windows ABI
        //  with their own bases baked in, so managed code today and the EE/VU0
        //  recompilers later can CALL straight into them.
        // ====================================================================
        private static void BuildChainImage()
        {
            X64Emitter x = AcquireCompileEmitter();

            // ---------------- entrances ----------------
            // SyncX86 is a first-class native entrance. It does not jump through the
            // exported RunX86Chain entry. Both entrances derive the same unsigned debt
            // independently and join only at the shared prologue label.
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
            EmitSyncDiagBegin(x, backend: 1);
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

            // Worker-only entrance. Ordinary run/sync calls retain fixed budgets.
            int workerEntry = x.Position;
            x.MovReg32Imm32(R8, 1);
            int workerBudgetReady = x.JmpRel32Placeholder();

            // Fixed-budget entrance: RCX already holds the exact pair budget.
            int budgetEntry = x.Position;
            x.Xor32RegReg(R8, R8);

            int sharedEntry = x.Position;
            x.PatchRel32(syncBudgetReady, budgetEntry);
            x.PatchRel32(budgetReady, budgetEntry);
            x.PatchRel32(workerBudgetReady, sharedEntry);

            // The prologue is also reachable on its own with an explicit pair budget in
            // RCX, for the differential verifier and the self-test, which step a fixed
            // number of pairs rather than following the EE.
            // Both entries fall into EmitPrologue below, so the frame is built on
            // either path. Placing the derive AFTER the prologue would make
            // RunX86Pairs skip 5 pushes and a 200-byte frame that the epilogue
            // still unwinds -- 240 bytes of X64Reg.RSP corruption. It only uses volatile
            // registers, so running it before the frame exists is safe.

            EmitPrologue(x);
            x.MovMem32(X64Reg.RSP, Reg.WorkerContinuation, R8);

            x.CmpMem32Imm8(X64Reg.RSP, Reg.WorkerContinuation, 0);
            int mxcsrWorker = x.JnzRel32Placeholder();
            x.MovReg64Imm64(RAX, PX86.PS2Emulator.EE.JITx86.EeThreadMxcsrAddress);
            x.Mov32(RAX, RAX, 0);
            x.MovMem32(X64Reg.RSP, MxcsrSaved, RAX);
            int mxcsrKnown = x.JmpRel32Placeholder();
            x.PatchRel32(mxcsrWorker, x.Position);
            EmitMxcsr(x, false, MxcsrSaved);
            x.PatchRel32(mxcsrKnown, x.Position);
            // Only the control bits decide: the saved word also carries the sticky
            // exception-status flags (precision is set by nearly every float op), which made
            // this test fail on every entry and every exit paid two serializing LDMXCSRs.
            x.Mov32(RAX, X64Reg.RSP, MxcsrSaved);
            x.And32Imm(RAX, 0xFFC0);
            x.Cmp32Imm(RAX, 0xFFC0);
            int mxcsrAlreadySet = x.JzRel32Placeholder();
            x.MovMem32Imm32(X64Reg.RSP, MxcsrChain, unchecked((int)0xFFC0));
            EmitMxcsr(x, true, MxcsrChain);
            x.CmpMem32Imm8(X64Reg.RSP, Reg.WorkerContinuation, 0);
            int mxcsrSetWorker = x.JnzRel32Placeholder();
            x.MovReg64Imm64(RAX, PX86.PS2Emulator.EE.JITx86.EeThreadMxcsrAddress);
            x.MovMem32Imm32(RAX, 0, unchecked((int)0xFFC0));
            x.PatchRel32(mxcsrSetWorker, x.Position);
            x.PatchRel32(mxcsrAlreadySet, x.Position);

            x.MovReg32Reg32(Reg.Limit, RCX);              // invocation budget for now
            x.MovReg64Imm64(Reg.Vu, (long)_vu.v1registers + Vu.Base);
            x.MovReg64Imm64(Reg.State, (long)_vu.runState + St.Base);

            // XMM6-XMM8 are nonvolatile under the Windows x64 ABI. Preserve the host
            // values once, then carry ACC/Q/I as fixed mirrors across every pair block.
            // Architectural memory is still updated at each producing instruction, so
            // managed/diagnostic consumers remain coherent; the mirrors only remove
            // repeated operand loads from hot arithmetic paths.
            x.MovdquStore(X64Reg.RSP, Reg.SavedAccXmm, Reg.AccXmm);
            x.MovdquStore(X64Reg.RSP, Reg.SavedQXmm, Reg.QXmm);
            x.MovdquStore(X64Reg.RSP, Reg.SavedIXmm, Reg.IXmm);
            x.MovdquStore(X64Reg.RSP, Reg.SavedFmacXmm, Reg.FmacXmm);
            x.MovdquLoad(Reg.FmacXmm, Reg.Vu, Vu.FmacPipe);
            x.MovdquLoad(Reg.AccXmm, Reg.Vu, Vu.ACC);
            x.MovdXmmFromMem32(Reg.QXmm, Reg.Vu, Vu.Q);
            x.MovdXmmFromMem32(Reg.IXmm, Reg.Vu, Vu.I);
            // This unit's clock IS the loop variable: it is loaded here, advanced once per
            // VU cycle, and stored back at the exit. Nothing levels it on the way in.
            x.Mov32(Reg.Cycles, Reg.State, St.Count);
            x.MovReg32Reg32(RAX, Reg.Cycles);
            x.Add32Imm(RAX, VU1.WorkerCycleSlice);
            x.MovMem32(X64Reg.RSP, Reg.WorkerEndCount, RAX);
            x.MovMem32Imm32(Reg.State, St.CyclesRan, 0);
            // CycleLimit is always the unsigned invocation budget. Reg.Limit becomes
            // the transient wrapping COUNT target used only inside this native call.
            x.MovMem32(Reg.State, St.CycleLimit, Reg.Limit);
            x.Add32RegReg(Reg.Limit, Reg.Cycles);
            x.MovReg64Imm64(Reg.Cache, CacheBase.ToInt64());
            x.MovReg64Imm64(Reg.Data, DataBase.ToInt64());
            x.MovReg64Imm64(Reg.Routines, 0); int routineTableImm = x.Position - 8;
            x.MovReg64Imm64(Reg.Exit, 0); int exitImm = x.Position - 8;

            x.MovMem32Imm32(Reg.State, St.ExitReason, (int)ExitReason.BudgetExpired);

            // A run is not re-entrant: the GIF hand-off below reaches code that asks
            // VU1 to sync, and a sync entered from in there would land back at this
            // same entry. VU1 is already level with itself at that point, so the
            // inner call retires nothing and leaves the outer one's state alone.
            x.CmpMem32Imm8(Reg.State, St.InRun, 0);
            int reentered = x.JnzRel32Placeholder();
            x.MovMem32Imm32(Reg.State, St.InRun, 1);

            // Whatever VU0's macro CTC2 asked for since the last run -- a reset, or a
            // new program through CMSAR1 -- is applied first, exactly as the top of
            // the interpreter's own Run does it. The request word is tested natively
            // so an ordinary entry, which is almost all of them, never leaves emitted
            // code: the managed handler is reached only when something was actually
            // asked for, because starting a program has to reach VIF.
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
                    x.PxorXmm(0, 0);
                    x.MovdquStore(Reg.Vu, Vu.FmacPipe, 0);
                    x.PxorXmm(Reg.FmacXmm, Reg.FmacXmm);
                    x.AndMem32Imm32(Reg.Vu, Vu.VPU_STAT, unchecked((int)~0xFF00u));
                    // Locked: these two words belong to VU0, whose own bits the EE writes
                    // while this runs on VU1's thread. Clearing VU1's half with a plain
                    // read-modify-write can swallow a VU0 update, and swallowing a busy-bit
                    // clear hangs whatever is polling for it.
                    x.MovReg64Imm64(R10, (long)&vu0.v0registers->VPU_STAT);
                    x.LockAndMem32Imm32(R10, 0, unchecked((int)~0xFF00u));
                    x.MovReg64Imm64(R10, (long)&vu0.v0registers->FBRST);
                    x.LockAndMem32Imm32(R10, 0, unchecked((int)~0xFF00u));
                    x.And32Imm(RAX, ~2);
                    x.MovMem32(R11, 0, RAX);
                    x.PatchRel32(nothingToReset, x.Position);
                    int resetDone = x.JmpRel32Placeholder();

                    x.PatchRel32(startRequested, x.Position);
                    x.MovdquStore(Reg.Vu, Vu.FmacPipe, Reg.FmacXmm);
                    EmitCallRoutine(x, Routine.ApplyVu0Control);
                    x.MovdquLoad(Reg.FmacXmm, Reg.Vu, Vu.FmacPipe);
                    // StartMicro may rebase the authoritative VU clock to the EE.
                    x.Mov32(Reg.Cycles, Reg.State, St.Count);
                    x.MovMem32Imm32(Reg.State, St.CyclesRan, 0);
                    x.MovReg32Reg32(RAX, Reg.Limit);
                    x.Sub32RegReg(RAX, Reg.Cycles);
                    x.MovMem32(Reg.State, St.CycleLimit, RAX);

                    x.PatchRel32(resetDone, x.Position);
                    x.PatchRel32(noRequest, x.Position);
                }
            }

            // ---------------- dispatch ----------------
            // Every re-entry after a GIF hand-off comes back through here, so a
            // transfer that took several qwords costs no managed driving at all.
            int dispatch = x.Position;
            // Wrap-safe: both are wrapping COUNT values, so the 32-bit difference is the
            // true forward distance. <= 0 means this unit has reached the EE.
            x.MovReg32Reg32(RAX, Reg.Limit);
            x.Sub32RegReg(RAX, Reg.Cycles);
            int noBudget = x.JzRel32Placeholder();
            x.CmpMem32Imm8(Reg.State, St.Running, 0);
            int notRunning = x.JzRel32Placeholder();
            x.CmpMem32Imm8(Reg.State, St.Stalled, 0);
            int stalled = x.JnzRel32Placeholder();

            // R10 = &cache[position >> 1]
            // Emitted code never raises this, so it settles once per invocation
            // instead of once per pair.
            x.MovMem32Imm32(Reg.State, St.BranchDelaySlotActive, 0);

            x.Mov32(RAX, Reg.Vu, Vu.Position);
            x.Shr32Imm(RAX, 1);
            x.And32Imm(RAX, PairIndexMask);
            x.MovMem32(Reg.Vu, Vu.TPC, RAX);
            x.Imul64RegImm32(RAX, Slot.Size);
            x.MovReg64Reg64(Reg.Pair, Reg.Cache);
            x.Add64RegReg(Reg.Pair, RAX);
            EmitJumpThroughPair(x, Slot.Entry);

            // ---------------- terminal blocks ----------------
            // Reached by a JMP out of a pair; X64Reg.RSP is at the frame base, exactly as
            // the entry block left it, so the exit block's teardown is always valid.
            // E bit retired. The program is over, so the pipelines, VPU_STAT and VIF's
            // view of it are settled before the run returns.
            int stopBlock = x.Position;
            x.MovMem32Imm32(Reg.State, St.ExitReason, (int)ExitReason.Stopped);
            x.MovdquStore(Reg.Vu, Vu.FmacPipe, Reg.FmacXmm);
            // The stop's own cycle, for VIF: what this invocation ran up to here, the
            // exit block's formula (start = target - budget).
            x.MovReg32Reg32(RAX, Reg.Cycles);
            x.Sub32RegReg(RAX, Reg.Limit);
            x.Add32(RAX, Reg.State, St.CycleLimit);
            x.MovMem32(Reg.State, St.CyclesRan, RAX);
            EmitCallRoutine(x, Routine.ManagedFinish);
            x.MovdquLoad(Reg.FmacXmm, Reg.Vu, Vu.FmacPipe);
            int stopToExit = x.JmpRel32Placeholder();

            // The pair has fully executed; only the GIF hand-off is left. It returns
            // whether VU1 carries on, and if it does the run continues here -- one
            // RunX86Chain call still covers a whole transfer.
            int xgkickBlock = x.Position;
            x.MovMem32Imm32(Reg.State, St.ExitReason, (int)ExitReason.XGKick);
            // Reached by a JMP from a pair, so X64Reg.RSP is at the frame base. AdvanceCycle
            // reaches the drain from one CALL deeper, so match that alignment here and
            // the routine sees the same stack shape from both.
            x.SubRspImm32(8);
            EmitCallRoutine(x, Routine.XgkickDrain);
            x.AddRspImm32(8);
            x.Cmp32Imm(RAX, 0);
            int xgkickToExit = x.JzRel32Placeholder();
            // R14 is nonvolatile and still holds the invocation's transient COUNT target.
            x.MovMem32Imm32(Reg.State, St.ExitReason, (int)ExitReason.BudgetExpired);
            int xgkickToDispatch = x.JmpRel32Placeholder();

            // T or D bit: the pair has executed and the program stops here.
            int interruptBlock = x.Position;
            x.MovMem32Imm32(Reg.State, St.ExitReason, (int)ExitReason.Interrupt);
            x.MovdquStore(Reg.Vu, Vu.FmacPipe, Reg.FmacXmm);
            // The stop's own cycle, for VIF: what this invocation ran up to here, the
            // exit block's formula (start = target - budget).
            x.MovReg32Reg32(RAX, Reg.Cycles);
            x.Sub32RegReg(RAX, Reg.Limit);
            x.Add32(RAX, Reg.State, St.CycleLimit);
            x.MovMem32(Reg.State, St.CyclesRan, RAX);
            EmitCallRoutine(x, Routine.ManagedInterrupt);
            x.MovdquLoad(Reg.FmacXmm, Reg.Vu, Vu.FmacPipe);
            int interruptToExit = x.JmpRel32Placeholder();

            // ---------------- exit ----------------
            int exitBlock = x.Position;
            x.PatchRel32(noBudget, exitBlock);
            x.PatchRel32(stalled, exitBlock);
            x.PatchRel32(stopToExit, exitBlock);
            x.PatchRel32(xgkickToExit, exitBlock);
            x.PatchRel32(interruptToExit, exitBlock);
            // Nothing to run this invocation: the budget is simply untouched.
            x.PatchRel32(notRunning, exitBlock);
            x.PatchRel32(xgkickToDispatch, dispatch);

            // A qword of an in-flight transfer came due mid-pair. The per-cycle
            // routine forces the exit by pulling the budget down, which lands the
            // pair here rather than on the terminal, so the hand-off is picked up
            // on the way out -- one test per chain exit, none per pair.
            x.CmpMem32Imm8(Reg.State, St.XgkickDrainDue, 0);
            x.PatchRel32(x.JnzRel32Placeholder(), xgkickBlock);

            x.MovdquStore(Reg.Vu, Vu.FmacPipe, Reg.FmacXmm);

            // While the program is still Running, publish only the VU clock actually
            // reached. XGKICK/GIF backpressure can return before the requested sync
            // target, and the unspent EE->VU debt must survive for the next run.
            // A stopped program has no carried debt; its terminal path settles the clock.
            x.CmpMem32Imm8(Reg.State, St.Running, 0);
            int stoppedClockAlreadySettled = x.JzRel32Placeholder();
            x.MovMem32(Reg.State, St.Count, Reg.Cycles);
            x.PatchRel32(stoppedClockAlreadySettled, x.Position);

            // Only the worker may extend a completed budget. Publish COUNT first so
            // required EE syncs can observe progress, and retain the original bounded
            // slice so pause/stop requests cannot be starved by a continuously running EE.
            x.CmpMem32Imm8(X64Reg.RSP, Reg.WorkerContinuation, 0);
            int fixedBudget = x.JzRel32Placeholder();
            x.CmpMem32Imm8(Reg.State, St.ExitReason, (sbyte)ExitReason.BudgetExpired);
            int workerBlocked = x.JnzRel32Placeholder();
            x.CmpMem32Imm8(Reg.State, St.Running, 0);
            int workerStopped = x.JzRel32Placeholder();
            x.CmpMem32Imm8(Reg.State, St.Stalled, 0);
            int workerStalled = x.JnzRel32Placeholder();
            x.Mov32(RDX, X64Reg.RSP, Reg.WorkerEndCount);
            x.Sub32RegReg(RDX, Reg.Cycles);
            int workerSliceSpent = x.JleRel32Placeholder();
            x.MovReg64Imm64(RAX, 0); int workerEeCountImm = x.Position - 8;
            x.Mov32(RCX, RAX, 0);
            x.Sub32RegReg(RCX, Reg.Cycles);
            int workerCaughtUp = x.JleRel32Placeholder();
            x.Cmp32RegReg(RCX, RDX);
            int workerDebtFits = x.JleRel32Placeholder();
            x.MovReg32Reg32(RCX, RDX);
            x.PatchRel32(workerDebtFits, x.Position);
            x.MovReg32Reg32(RAX, Reg.Cycles);
            x.Sub32RegReg(RAX, Reg.Limit);
            x.Add32RegReg(RAX, RCX);
            x.Add32(RAX, Reg.State, St.CycleLimit);
            x.MovMem32(Reg.State, St.CycleLimit, RAX);
            x.MovReg32Reg32(Reg.Limit, Reg.Cycles);
            x.Add32RegReg(Reg.Limit, RCX);
            x.PatchRel32(x.JmpRel32Placeholder(), dispatch);
            int workerDone = x.Position;
            x.PatchRel32(fixedBudget, workerDone);
            x.PatchRel32(workerBlocked, workerDone);
            x.PatchRel32(workerStopped, workerDone);
            x.PatchRel32(workerStalled, workerDone);
            x.PatchRel32(workerSliceSpent, workerDone);
            x.PatchRel32(workerCaughtUp, workerDone);
            x.Mov32(RAX, Reg.Vu, Vu.Position);
            x.Shr32Imm(RAX, 1);
            x.And32Imm(RAX, PairIndexMask);
            x.MovMem32(Reg.Vu, Vu.TPC, RAX);
            x.MovMem32Imm32(Reg.State, St.InRun, 0);

            // Report what actually retired. start = target - budget, so
            // ran = current - target + budget, all modulo uint32.
            x.MovReg32Reg32(RAX, Reg.Cycles);
            x.Sub32RegReg(RAX, Reg.Limit);
            x.Add32(RAX, Reg.State, St.CycleLimit);
            x.MovMem32(Reg.State, St.CyclesRan, RAX);
            EmitSyncDiagEnd(x);

            // Shared teardown. The re-entry path joins here with EAX already zero so
            // it cannot clear the outer run's InRun or overwrite its cycle count.
            int teardown = x.Position;
            // Only restore when entry actually changed it. EAX already holds the
            // return value here, so the test reads the saved word in place.
            x.Mov32(RDX, X64Reg.RSP, MxcsrSaved);
            x.And32Imm(RDX, 0xFFC0);
            x.Cmp32Imm(RDX, 0xFFC0);
            int mxcsrUnchanged = x.JzRel32Placeholder();
            EmitMxcsr(x, true, MxcsrSaved);
            x.CmpMem32Imm8(X64Reg.RSP, Reg.WorkerContinuation, 0);
            int mxcsrRestoreWorker = x.JnzRel32Placeholder();
            x.Mov32(RDX, X64Reg.RSP, MxcsrSaved);
            x.MovReg64Imm64(R11, PX86.PS2Emulator.EE.JITx86.EeThreadMxcsrAddress);
            x.MovMem32(R11, 0, RDX);
            x.PatchRel32(mxcsrRestoreWorker, x.Position);
            x.PatchRel32(mxcsrUnchanged, x.Position);
            x.MovdquLoad(Reg.AccXmm, X64Reg.RSP, Reg.SavedAccXmm);
            x.MovdquLoad(Reg.QXmm, X64Reg.RSP, Reg.SavedQXmm);
            x.MovdquLoad(Reg.IXmm, X64Reg.RSP, Reg.SavedIXmm);
            x.MovdquLoad(Reg.FmacXmm, X64Reg.RSP, Reg.SavedFmacXmm);
            x.AddRspImm32(Reg.FrameBytes);
            for (int i = Reg.Preserved.Length - 1; i >= 0; i--)
                x.Pop(Reg.Preserved[i]);
            x.Ret();

            // A sync asked for from inside a run: nothing to do, nothing retired.
            x.PatchRel32(reentered, x.Position);
            x.Xor32RegReg(RAX, RAX);
            x.PatchRel32(x.JmpRel32Placeholder(), teardown);

            // Sync gate rejection returns directly; it never entered the chain frame.
            int syncIdleReturn = x.Position;
            x.PatchRel32(syncIdle, syncIdleReturn);
            x.PatchRel32(syncBusy, syncIdleReturn);
            x.Xor32RegReg(RAX, RAX);
            x.Ret();

            // ---------------- shared helpers ----------------
            int advanceCycle = x.Position;
            EmitAdvanceCycleBody(x, -1, asRoutine: true);

            int advanceSpecial = x.Position;
            EmitAdvanceSpecialRoutine(x);

            int advanceBurst = x.Position;
            EmitAdvanceBurstRoutine(x);

            int stallSpan = x.Position;
            EmitStallSpanRoutine(x);

            int commitQ = x.Position;
            EmitCommitQRoutine(x);

            int fmacHazard = x.Position;
            EmitFmacHazardRoutine(x);

            int xgkickDrain = x.Position;
            EmitXgkickDrain(x, cdi: true);

            // VU0 has had this since its COP2 macros needed it -- CFC2.I / QMFC2.I stall the
            // EE until VU0's program ends. VU1 has no macro instructions, so nothing in the
            // EE's instruction set ever waited on it and this was never built. VIF does wait
            // on it though (a VU-synchronized command arriving while VBS1/VEW is set), and
            // with the clock model a VU1 that has reached the EE's COUNT gets no budget, so
            // "wait for it to finish on its own" never completes. There is no Wait variant:
            // the M-bit park exists for VU0's macros and VU1 has no MBitBreak.
            int finishEntry = x.Position;
            EmitFinishRoutine(x, out int finishTargetImm);

            // ---------------- routine table ----------------
            // 16-byte aligned so the broadcast constants that follow the table can be
            // read as SSE memory operands; the table is a whole number of 16-byte rows,
            // so the block after it inherits that alignment.
            while ((x.Position & 15) != 0) x.Code.Add(0xCC);
            int table = x.Position;
            for (int slot = 0; slot < Routine.Slots; slot += 8) x.Code.AddI64(0);
            for (int pad = Routine.Slots; pad < Routine.ConstBlock; pad += 8) x.Code.AddI64(0);

            // The float clamp constants. They used to be built into callee-saved XMM
            // registers on every invocation -- four 16-byte spills of the host's
            // copies, twelve instructions to rebuild ours, and four reloads on the way
            // out -- which a two-cycle sync entry paid in full for nothing. Here they
            // are part of the image and every use reads them in place.
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0x7F7FFFFF);
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(unchecked((int)0xFF7FFFFFu));
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0x00800000);

            // Shared emitters also address the CDI conversion and MAC flag constants.
            // Keep these in the image, immediately after the three clamp vectors.
            ReadOnlySpan<uint> broadcast =
            [
                0x41800000u, 0x45800000u, 0x47000000u,
                0x3D800000u, 0x39800000u, 0x38000000u,
                0x7FFFFFFFu, 0x4EFFFFFFu, 0x021F021Fu,
            ];
            for (int c = 0; c < broadcast.Length; c++)
                for (int lane = 0; lane < 4; lane++)
                    x.Code.AddI32(unchecked((int)broadcast[c]));

            for (int vf = 0; vf < 32; vf++)
                for (int lane = 0; lane < 4; lane++)
                    x.Code.AddI32((0x200 | vf) * 0x10001);
            for (int mask = 0; mask < 16; mask++)
                for (int lane = 0; lane < 4; lane++)
                    x.Code.AddI32((mask << 5) * 0x10001);
            for (int lane = 0; lane < 4; lane++)
                x.Code.AddI32(lane < 3 ? 0x02000200 : 0);
            // ConstAlign: the FMAC adder alignment vectors.
            // (Routine.ConstAlign follows ConstFmacActive directly.)
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0x7F800000);
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0x0C000000);
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(unchecked((int)0xBF800000u));
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0);
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0x0B800000);   // +64: 23 << 23 (AlignAddendsAvx)

            IntPtr baseAddress = JITx86ExecutableMemory.Allocate(x, x.Position);

            ChainEntry = baseAddress + runEntry;
            ChainBudgetEntry = baseAddress + budgetEntry;
            RoutineTable = baseAddress + table;
            // A slot VIF has not published, and a pair no emitter would build, both
            // resolve to the stop block: the program ends instead of jumping into
            // whatever that slot happens to hold. Neither is a reachable path in a
            // correctly published program, and neither costs the VU a test.
            _stopBlock = baseAddress + stopBlock;

            // Absolute addresses are written after allocation, before the chain can
            // ever be entered: emitted code only ever loads them, never carries them.
            *(long*)(baseAddress + routineTableImm) = baseAddress + table;
            *(long*)(baseAddress + exitImm) = baseAddress + exitBlock;
            *(long*)(baseAddress + table + Routine.AdvanceCycle) = baseAddress + advanceCycle;
            *(long*)(baseAddress + table + Routine.AdvanceSpecial) = baseAddress + advanceSpecial;
            *(long*)(baseAddress + table + Routine.AdvanceBurst) = baseAddress + advanceBurst;
            *(long*)(baseAddress + table + Routine.StallCycle) = baseAddress + stallSpan;
            *(long*)(baseAddress + table + Routine.FmacHazard) = baseAddress + fmacHazard;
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

            // Resolve the COUNT source used independently by RunX86Chain and SyncX86.
            *(long*)(baseAddress + syncEeCountImm) = EeSyncCounterAddress();
            *(long*)(baseAddress + eeCountImm) = EeSyncCounterAddress();
            *(long*)(baseAddress + workerEeCountImm) = EeSyncCounterAddress();
            *(long*)(baseAddress + finishTargetImm) = baseAddress + budgetEntry;

            // ABI entry points into the shared native chain.
            _vu.RunX86Chain = (delegate* unmanaged<int>)(baseAddress + runEntry);
            _vu.RunX86WorkerPairs = (delegate* unmanaged<uint, int>)(baseAddress + workerEntry);
            _vu.RunX86Pairs = (delegate* unmanaged<uint, int>)(baseAddress + budgetEntry);
            _vu.SyncX86 = (delegate* unmanaged<int>)(baseAddress + syncEntry);
            _vu.FinishX86 = (delegate* unmanaged<int>)(baseAddress + finishEntry);
        }

        internal const int PairIndexMask = 2047;
        private const int MxcsrSaved = 88;
        private const int MxcsrChain = 92;

        // Address of the EE's CP0 COUNT. What VU1 owes the EE is COUNT minus its own
        // clock, so this is the only EE-side thing the chain has to reach; the counter
        // that used to live here accumulated the same number one instruction at a time.
        private static long EeSyncCounterAddress()
        {
            PX86.PS2Emulator.EE.EE ee = _vu.Cpu;
            if (ee == null || ee.runState == null)
                return 0;
            return (long)(ee.CPr + 9);
        }

        private static void EmitFinishRoutine(X64Emitter x, out int targetImm)
        {
            // TEMPORARY: FinishX86 must never sit in an internal retry loop. Random hard
            // freezes have repeatedly trapped the emulation thread inside native finish/sync
            // execution while waiting for state that can only change after returning to the
            // scheduler. Until that infinite-loop source is fully resolved, do exactly one
            // bounded 4096-cycle run and report the finish call as done.
            x.SubRspImm32(40);

            x.MovReg32Imm32(RCX, 4096);
            x.MovReg64Imm64(R11, 0); targetImm = x.Position - 8;
            x.CallReg(R11);

            // Report done regardless of whether the microprogram itself is still Running.
            x.Xor32RegReg(RAX, RAX);
            x.AddRspImm32(40);
            x.Ret();
        }

        private const int SyncDiagRecordMask = 255;
        private const int SyncDiagRecordShift = 5; // 8 uints = 32 bytes

        // RCX holds the requested sync debt. Diagnostic state lives in its own
        // unmanaged block and this path emits only direct stores -- no helper call.
        [System.Diagnostics.Conditional("VU_SYNC_TRACE")]
        private static void EmitSyncDiagBegin(X64Emitter x, int backend)
        {
            x.MovReg64Imm64(R11, (long)NativeSyncDiag);
            x.MovMem32Imm32(R11, SD.Active, 1);
            x.MovMem32Imm32(R11, SD.Backend, backend);
            x.MovMem32(R11, SD.Requested, RCX);

            x.MovReg64Imm64(R10, (long)_vu.runState + St.Base);
            x.Mov32(RDX, R10, St.Count);
            x.MovMem32(R11, SD.StartCount, RDX);

            x.MovReg64Imm64(R10, (long)_vu.v1registers + Vu.Base);
            x.Mov32(RDX, R10, Vu.Position);
            x.Shl32Imm(RDX, 2);
            x.MovMem32(R11, SD.StartPc, RDX);
        }

        // EAX is cycles actually retired. Finalize one record with direct stores and
        // leave EAX untouched for the native caller.
        [System.Diagnostics.Conditional("VU_SYNC_TRACE")]
        private static void EmitSyncDiagEnd(X64Emitter x)
        {
            x.MovReg64Imm64(RDX, (long)NativeSyncDiag);
            x.CmpMem32Imm8(RDX, SD.Active, 0);
            int none = x.JzRel32Placeholder();

            x.Mov32(R10, RDX, SD.Write);
            x.And32Imm(R10, SyncDiagRecordMask);
            x.Shl64Imm(R10, SyncDiagRecordShift);
            x.MovReg64Reg64(R11, RDX);
            x.Add64RegReg(R11, R10);

            x.Mov32(R10, RDX, SD.Backend);
            x.MovMem32(R11, SD.Ring + 0, R10);
            x.Mov32(R10, RDX, SD.Requested);
            x.MovMem32(R11, SD.Ring + 4, R10);
            x.MovMem32(R11, SD.Ring + 8, RAX);
            x.Mov32(R10, RDX, SD.StartPc);
            x.MovMem32(R11, SD.Ring + 12, R10);
            x.Mov32(R10, Reg.Vu, Vu.Position);
            x.Shl32Imm(R10, 2);
            x.MovMem32(R11, SD.Ring + 16, R10);
            x.Mov32(R10, RDX, SD.StartCount);
            x.MovMem32(R11, SD.Ring + 20, R10);
            x.Mov32(R10, Reg.State, St.Count);
            x.MovMem32(R11, SD.Ring + 24, R10);
            x.Mov32(R10, Reg.State, St.ExitReason);
            x.Shl32Imm(R10, 8);
            x.Mov32(RCX, Reg.State, St.Running);
            x.And32Imm(RCX, 0xFF);
            x.Or32RegReg(R10, RCX);
            x.MovMem32(R11, SD.Ring + 28, R10);

            x.Mov32(R10, RDX, SD.Write);
            x.Add32Imm(R10, 1);
            x.MovMem32(RDX, SD.Write, R10);
            x.MovMem32Imm32(RDX, SD.Active, 0);
            x.PatchRel32(none, x.Position);
        }

        // ====================================================================
        //  One VU cycle, chain ABI: EAX carries the cycle's packed FMAC producer
        //  (zero for a stalled cycle) and the bases are already live.
        // ====================================================================
        // One VU cycle.
        //
        // A pair emits this INLINE: the call and the return were two executed
        // instructions per pair for a body this short, and the producer word is a
        // compile-time constant at the call site, so passing it in EAX cost a third.
        // Inlined it becomes an immediate store and all three go away.
        //
        // The routine form still exists for the stall path, which advances a cycle
        // with no producer and has no constant to fold.
        //   producerImmediate >= 0 : store it directly into pipe stage 0
        //   producerImmediate <  0 : stage 0 comes from EAX, as a routine
        private static void EmitAdvanceCycleBody(X64Emitter x, int producerImmediate,
            bool asRoutine)
        {
            // FMAC pipe shift: stage3 <- stage2 <- stage1 <- stage0 <- EAX.
            x.Pslldq(Reg.FmacXmm, 4);
            if (producerImmediate != 0)
            {
                if (producerImmediate >= 0) x.MovReg32Imm32(RAX, producerImmediate);
                x.Pinsrd(Reg.FmacXmm, RAX, 0);
            }

            // Flag clock, unconditional, so it sits above the gate.
            x.AddMem64Imm8(Reg.Vu, Vu.FlagCycle, 1);

            // Six ints, one 24-byte aligned block, three 8-byte loads: "is ANYTHING special
            // happening this cycle". Everything below is a no-op when all six are zero --
            // the pipes skip on <= 0, the latch releases would store a zero that is already
            // there, the backup window skips on <= 0 and the XGKICK block is gated on its
            // own enable -- and all six zero is the normal cycle. RAX is free here: the
            // producer word it arrived in was consumed by the FMAC shift above.
            x.Mov64(RAX, Reg.State, St.WaitForQ);
            x.Or64(RAX, Reg.State, St.QBusy);
            x.Or64(RAX, Reg.State, St.VIBackupCycles);
            int nothingSpecial = x.JzRel32Placeholder();

            // FDIV pipe: one cycle closer, publishing Q on the cycle it lands.
            x.CmpMem32Imm8(Reg.State, St.QBusy, 0);
            int noQ = x.JleRel32Placeholder();
            x.AddMem32Imm32(Reg.State, St.QBusy, -1);
            int qStillBusy = x.JnzRel32Placeholder();
            x.CmpMem32Imm8(Reg.State, St.PendingQValid, 0);
            int noPendingQ = x.JzRel32Placeholder();
            EmitCallRoutine(x, Routine.CommitQ);
            x.PatchRel32(noQ, x.Position);
            x.PatchRel32(qStillBusy, x.Position);
            x.PatchRel32(noPendingQ, x.Position);

            // EFU pipe.
            x.CmpMem32Imm8(Reg.State, St.PBusy, 0);
            int noP = x.JleRel32Placeholder();
            x.AddMem32Imm32(Reg.State, St.PBusy, -1);
            x.PatchRel32(noP, x.Position);

            // An idle pipe releases its wait latch.
            x.CmpMem32Imm8(Reg.State, St.QBusy, 0);
            int qWait = x.JnzRel32Placeholder();
            x.MovMem32Imm32(Reg.State, St.WaitForQ, 0);
            x.PatchRel32(qWait, x.Position);
            x.CmpMem32Imm8(Reg.State, St.PBusy, 0);
            int pWait = x.JnzRel32Placeholder();
            x.MovMem32Imm32(Reg.State, St.WaitForP, 0);
            x.PatchRel32(pWait, x.Position);

            // Integer-pipeline backup window. Still tested on its own: the gate may have
            // fired for a busy pipe instead of for this.

            x.CmpMem32Imm8(Reg.State, St.VIBackupCycles, 0);
            int noBackup = x.JleRel32Placeholder();
            x.AddMem32Imm32(Reg.State, St.VIBackupCycles, -1);
            x.PatchRel32(noBackup, x.Position);

            // The flag rings are NOT scanned here any more. Publishing every ready
            // entry on every pair cost a four-slot unrolled scan -- roughly 64
            // instructions of the ~100 this routine ran per pair -- to serve the three
            // instructions in the set that ever read a committed flag. An entry can
            // only be LOST when its slot is recycled, so the producers fold the
            // outgoing entry as they evict it (FoldEvictedFlagSlot/FoldEvictedClipSlot)
            // and ReadVisibleFlag still scans the four live slots. Same candidate set,
            // same answer, off the per-pair path entirely.

            // XGKICK pacing. The interpreter pays one credit per executed cycle and
            // offers the transfer to the GIF straight after (AdvanceXgkickClock then
            // TransferXgkick(false)); below a qword's worth of credit that offer does
            // nothing, so the chain only has to leave once a qword is actually due.
            //
            // The exit costs the pair nothing: instead of a test on every retire, the
            // budget register is pulled down to the cycle count that is about to be
            // reached, so the compare the pair already makes falls out of the chain.
            x.CmpMem32Imm8(Reg.State, St.XgkickEnabled, 0);
            int noTransfer = x.JzRel32Placeholder();
            x.AddMem32Imm32(Reg.State, St.XgkickCycleCredit, 1);
            x.CmpMem32Imm8(Reg.State, St.XgkickCycleCredit, VU1.XgkickDrainCreditThreshold);
            int notDue = x.JlRel32Placeholder();

            // The qword is due. Hand it over right here: leaving cost the pair its
            // budget compare, the exit block, a jump to the hand-off and a full trip
            // back through dispatch -- every second cycle for as long as a transfer
            // streams, which during heavy geometry is continuous.
            //
            // Arming is untouched: the gate above is XgkickEnabled, which an XGKICK that
            // has only recorded its request has not set yet, so the pair still reaches
            // the hand-off block for that and pays its credit there.
            // The drain CALLs the GIF out of its own frame, so X64Reg.RSP has to be 16-byte
            // aligned at those calls. It inherits that from two pushed return addresses:
            // the pair's CALL into this routine, and this routine's CALL into the drain.
            // Inlined there is only one of them, so the missing 8 bytes go back here --
            // without them the drain's callees write their home area 8 bytes off, which is
            // exactly what corrupted PATH1 the last time this routine was inlined.
            if (!asRoutine)
                x.SubRspImm32(8);
            EmitCallRoutine(x, Routine.XgkickDrain);
            if (!asRoutine)
                x.AddRspImm32(8);
            x.Cmp32Imm(RAX, 0);
            int keepRunning = x.JnzRel32Placeholder();

            // The GIF would not take it, so the run ends exactly as it used to. The
            // hand-off already happened, so the exit block has nothing left to route.
            x.MovMem32Imm32(Reg.State, St.ExitReason, (int)ExitReason.XGKick);
            x.MovReg64Reg64(Reg.Limit, Reg.Cycles);

            x.PatchRel32(keepRunning, x.Position);
            x.PatchRel32(noTransfer, x.Position);
            x.PatchRel32(notDue, x.Position);

            // One VU cycle -- a retired pair OR a stall. Both count, because the budget
            // this is measured against is what the old vuSyncCycles counter handed to
            // Run(), and Run()'s loop bound was incremented on stall cycles too. A stall
            // therefore costs the run one of its cycles, exactly as before.
            x.PatchRel32(nothingSpecial, x.Position);

            x.Add64Imm(Reg.Cycles, 1);

            if (asRoutine)
                x.Ret();
        }


        // Hot issued-pair cycle.  One pair remains one architectural cycle.  Only the
        // rare Q/P/VI/XGKICK work is moved out of line; the FMAC shift, flag clock and
        // cycle count stay in the pair so sync/budget boundaries are unchanged.
        private static void EmitPairAdvanceCycleHot(X64Emitter x, int producerImmediate)
        {
            x.Pslldq(Reg.FmacXmm, 4);
            if (producerImmediate != 0)
            {
                x.MovReg32Imm32(RAX, producerImmediate);
                x.Pinsrd(Reg.FmacXmm, RAX, 0);
            }
            x.AddMem64Imm8(Reg.Vu, Vu.FlagCycle, 1);

            x.Mov64(RAX, Reg.State, St.WaitForQ);
            x.Or64(RAX, Reg.State, St.QBusy);
            x.Or64(RAX, Reg.State, St.VIBackupCycles);
            int ordinary = x.JzRel32Placeholder();
            EmitCallRoutine(x, Routine.AdvanceSpecial);
            x.PatchRel32(ordinary, x.Position);
            x.Add64Imm(Reg.Cycles, 1);
        }

        // Cold half of an issued-pair cycle.  It deliberately does not shift FMAC,
        // tick FlagCycle or increment Reg.Cycles; those already happened/will happen
        // in the pair block.  XGKICK therefore retains its old timing: if a due qword
        // cannot be accepted this routine pulls Reg.Limit down to the pre-increment
        // cycle value and the pair's normal budget check exits immediately afterwards.
        private static void EmitAdvanceSpecialRoutine(X64Emitter x)
        {
            x.CmpMem32Imm8(Reg.State, St.QBusy, 0);
            int noQ = x.JleRel32Placeholder();
            x.AddMem32Imm32(Reg.State, St.QBusy, -1);
            int qStillBusy = x.JnzRel32Placeholder();
            x.CmpMem32Imm8(Reg.State, St.PendingQValid, 0);
            int noPendingQ = x.JzRel32Placeholder();
            EmitCallRoutine(x, Routine.CommitQ);
            x.PatchRel32(noQ, x.Position);
            x.PatchRel32(qStillBusy, x.Position);
            x.PatchRel32(noPendingQ, x.Position);

            x.CmpMem32Imm8(Reg.State, St.PBusy, 0);
            int noP = x.JleRel32Placeholder();
            x.AddMem32Imm32(Reg.State, St.PBusy, -1);
            x.PatchRel32(noP, x.Position);

            x.CmpMem32Imm8(Reg.State, St.QBusy, 0);
            int qWait = x.JnzRel32Placeholder();
            x.MovMem32Imm32(Reg.State, St.WaitForQ, 0);
            x.PatchRel32(qWait, x.Position);
            x.CmpMem32Imm8(Reg.State, St.PBusy, 0);
            int pWait = x.JnzRel32Placeholder();
            x.MovMem32Imm32(Reg.State, St.WaitForP, 0);
            x.PatchRel32(pWait, x.Position);

            x.CmpMem32Imm8(Reg.State, St.VIBackupCycles, 0);
            int noBackup = x.JleRel32Placeholder();
            x.AddMem32Imm32(Reg.State, St.VIBackupCycles, -1);
            x.PatchRel32(noBackup, x.Position);

            x.CmpMem32Imm8(Reg.State, St.XgkickEnabled, 0);
            int noTransfer = x.JzRel32Placeholder();
            x.AddMem32Imm32(Reg.State, St.XgkickCycleCredit, 1);
            x.CmpMem32Imm8(Reg.State, St.XgkickCycleCredit, VU1.XgkickDrainCreditThreshold);
            int notDue = x.JlRel32Placeholder();
            EmitCallRoutine(x, Routine.XgkickDrain);
            x.Cmp32Imm(RAX, 0);
            int keepRunning = x.JnzRel32Placeholder();
            x.MovMem32Imm32(Reg.State, St.ExitReason, (int)ExitReason.XGKick);
            x.MovReg64Reg64(Reg.Limit, Reg.Cycles);
            x.PatchRel32(keepRunning, x.Position);
            x.PatchRel32(noTransfer, x.Position);
            x.PatchRel32(notDue, x.Position);
            x.Ret();
        }

        // Advance ECX pure stall cycles in one shot. No instruction issues and the
        // micro PC does not move. Callers clamp ECX to the remaining EE/VU budget;
        // VU1 additionally uses this only while XGKICK is inactive, because PATH1
        // credit/backpressure can become observable at an intermediate cycle.
        //
        // This is architecturally identical to calling AdvanceCycle ECX times: FMAC
        // ages, Q/P/VI countdowns age, FlagCycle advances, completed Q is published,
        // and Reg.Cycles advances by exactly ECX. It just removes the per-cycle native
        // call/branch loop for long FDIV/EFU waits.
        private static void EmitAdvanceBurstRoutine(X64Emitter x)
        {
            // Preserve the requested span across CommitQ, whose scratch ABI may clobber
            // every volatile GPR.
            x.MovMem32(X64Reg.RSP, Reg.ScratchSpare, RCX);

            // FMAC pipe: no producer is issued during a stall span, so after four or
            // more cycles it is completely empty. Short spans are shifted exactly.
            x.Cmp32Imm(RCX, 4);
            int shortFmac = x.JlRel32Placeholder();
            x.PxorXmm(Reg.FmacXmm, Reg.FmacXmm);
            int fmacDoneJump = x.JmpRel32Placeholder();

            x.PatchRel32(shortFmac, x.Position);
            x.Cmp32Imm(RCX, 3);
            int notThree = x.JnzRel32Placeholder();
            x.Pslldq(Reg.FmacXmm, 12);
            int threeDone = x.JmpRel32Placeholder();

            x.PatchRel32(notThree, x.Position);
            x.Cmp32Imm(RCX, 2);
            int notTwo = x.JnzRel32Placeholder();
            x.Pslldq(Reg.FmacXmm, 8);
            int twoDone = x.JmpRel32Placeholder();

            x.PatchRel32(notTwo, x.Position);
            // ECX == 1.
            x.Pslldq(Reg.FmacXmm, 4);

            int fmacDone = x.Position;
            x.PatchRel32(fmacDoneJump, fmacDone);
            x.PatchRel32(threeDone, fmacDone);
            x.PatchRel32(twoDone, fmacDone);

            // Flag readiness is timestamp based, so elapsed stall time is one add.
            x.Mov64(RAX, Reg.Vu, Vu.FlagCycle);
            x.Mov32(RCX, X64Reg.RSP, Reg.ScratchSpare);
            x.Add64RegReg(RAX, RCX);
            x.MovMem64(Reg.Vu, Vu.FlagCycle, RAX);

            // Q pipeline. If the burst crosses completion, publish exactly once. No
            // instruction executes inside the burst, so publishing at the end produces
            // the same architectural state as the per-cycle loop.
            x.Mov32(RAX, Reg.State, St.QBusy);
            x.Cmp32Imm(RAX, 0);
            int qDone = x.JleRel32Placeholder();
            x.Mov32(RCX, X64Reg.RSP, Reg.ScratchSpare);
            x.Cmp32RegReg(RAX, RCX);
            int qStillBusy = x.JgRel32Placeholder();
            x.MovMem32Imm32(Reg.State, St.QBusy, 0);
            x.CmpMem32Imm8(Reg.State, St.PendingQValid, 0);
            int qNoPending = x.JzRel32Placeholder();
            EmitCallRoutine(x, Routine.CommitQ);
            int qAfterCommit = x.JmpRel32Placeholder();
            x.PatchRel32(qNoPending, x.Position);
            int qZeroDone = x.Position;
            x.PatchRel32(qAfterCommit, qZeroDone);
            int qFinishJump = x.JmpRel32Placeholder();

            x.PatchRel32(qStillBusy, x.Position);
            x.Mov32(RCX, X64Reg.RSP, Reg.ScratchSpare);
            x.Sub32RegReg(RAX, RCX);
            x.MovMem32(Reg.State, St.QBusy, RAX);
            int qFinish = x.Position;
            x.PatchRel32(qFinishJump, qFinish);
            x.PatchRel32(qDone, qFinish);

            // P pipeline: result data is already parked in P; only visibility countdown
            // remains, so this is a saturating subtract.
            x.Mov32(RAX, Reg.State, St.PBusy);
            x.Cmp32Imm(RAX, 0);
            int pDone = x.JleRel32Placeholder();
            x.Mov32(RCX, X64Reg.RSP, Reg.ScratchSpare);
            x.Cmp32RegReg(RAX, RCX);
            int pStillBusy = x.JgRel32Placeholder();
            x.MovMem32Imm32(Reg.State, St.PBusy, 0);
            int pFinishJump = x.JmpRel32Placeholder();
            x.PatchRel32(pStillBusy, x.Position);
            x.Mov32(RCX, X64Reg.RSP, Reg.ScratchSpare);
            x.Sub32RegReg(RAX, RCX);
            x.MovMem32(Reg.State, St.PBusy, RAX);
            int pFinish = x.Position;
            x.PatchRel32(pFinishJump, pFinish);
            x.PatchRel32(pDone, pFinish);

            // Two-cycle VI backup visibility is another saturating subtract.
            x.Mov32(RAX, Reg.State, St.VIBackupCycles);
            x.Cmp32Imm(RAX, 0);
            int viDone = x.JleRel32Placeholder();
            x.Mov32(RCX, X64Reg.RSP, Reg.ScratchSpare);
            x.Cmp32RegReg(RAX, RCX);
            int viStill = x.JgRel32Placeholder();
            x.MovMem32Imm32(Reg.State, St.VIBackupCycles, 0);
            int viFinishJump = x.JmpRel32Placeholder();
            x.PatchRel32(viStill, x.Position);
            x.Mov32(RCX, X64Reg.RSP, Reg.ScratchSpare);
            x.Sub32RegReg(RAX, RCX);
            x.MovMem32(Reg.State, St.VIBackupCycles, RAX);
            int viFinish = x.Position;
            x.PatchRel32(viFinishJump, viFinish);
            x.PatchRel32(viDone, viFinish);

            x.CmpMem32Imm8(Reg.State, St.QBusy, 0);
            int qWait = x.JnzRel32Placeholder();
            x.MovMem32Imm32(Reg.State, St.WaitForQ, 0);
            x.PatchRel32(qWait, x.Position);
            x.CmpMem32Imm8(Reg.State, St.PBusy, 0);
            int pWait = x.JnzRel32Placeholder();
            x.MovMem32Imm32(Reg.State, St.WaitForP, 0);
            x.PatchRel32(pWait, x.Position);

            x.Mov32(RCX, X64Reg.RSP, Reg.ScratchSpare);
            x.Add64RegReg(Reg.Cycles, RCX);
            x.Ret();
        }

        // One shared stall-span engine for FMAC, Q and P interlocks.  ECX is the
        // number of elapsed VU cycles required.  A partial budget exits with the pair
        // still current; a full span returns to the pair body.  PATH1-active VU1 keeps
        // exact one-cycle XGKICK observability.
        private static void EmitStallSpanRoutine(X64Emitter x)
        {
            x.Cmp32Imm(RCX, 0);
            int empty = x.JleRel32Placeholder();

            x.CmpMem32Imm8(Reg.State, St.XgkickEnabled, 0);
            int burst = x.JzRel32Placeholder();

            // XGKICK can become observable on any intermediate cycle.
            x.MovMem32(X64Reg.RSP, Reg.ScratchSpare, RCX);
            int slowLoop = x.Position;
            x.Xor32RegReg(RAX, RAX);

            // StallSpan itself was entered by CALL.  AdvanceCycle can in turn CALL
            // XgkickDrain, which then calls the GIF / managed publish thunks.  Without
            // this 8-byte pad that extra StallSpan return address flips the Windows-x64
            // call-site alignment compared with the original Pair -> AdvanceCycle ->
            // XgkickDrain path.  Keep the drain's nested calls on the exact stack shape
            // they had before StallSpan was introduced.
            x.SubRspImm32(8);
            EmitCallRoutine(x, Routine.AdvanceCycle);
            x.AddRspImm32(8);

            x.MovReg32Reg32(RAX, Reg.Limit);
            x.Sub32RegReg(RAX, Reg.Cycles);
            int slowSpent = x.JzRel32Placeholder();
            x.Mov32(RCX, X64Reg.RSP, Reg.ScratchSpare);
            x.Add32Imm(RCX, -1);
            x.MovMem32(X64Reg.RSP, Reg.ScratchSpare, RCX);
            x.Cmp32Imm(RCX, 0);
            int slowAgain = x.JgRel32Placeholder();
            x.Ret();
            x.PatchRel32(slowAgain, slowLoop);
            x.PatchRel32(slowSpent, x.Position);
            x.AddRspImm32(8);
            x.JmpReg(Reg.Exit);

            // No PATH1 visibility inside the span: age as one exact native burst.
            x.PatchRel32(burst, x.Position);
            x.MovReg32Reg32(RDX, Reg.Limit);
            x.Sub32RegReg(RDX, Reg.Cycles);
            x.Cmp32Imm(RDX, 0);
            int noBudget = x.JzRel32Placeholder();
            x.Cmp32RegReg(RDX, RCX);
            int partial = x.JbRel32Placeholder();
            EmitCallRoutine(x, Routine.AdvanceBurst);
            x.Ret();

            x.PatchRel32(partial, x.Position);
            x.MovReg32Reg32(RCX, RDX);
            EmitCallRoutine(x, Routine.AdvanceBurst);
            x.AddRspImm32(8);
            x.JmpReg(Reg.Exit);

            x.PatchRel32(noBudget, x.Position);
            x.AddRspImm32(8);
            x.JmpReg(Reg.Exit);
            x.PatchRel32(empty, x.Position);
            x.Ret();
        }

        // ====================================================================
        //  Publish a finished FDIV result into Q and fold its I/D bits into
        //  STATUS and all four STATUS instances.
        // ====================================================================
        private static void EmitCommitQRoutine(X64Emitter x, bool updateQMirror = true)
        {
            x.Mov32(RAX, Reg.State, St.PendingQ);
            x.MovMem32(Reg.Vu, Vu.Q, RAX);
            if (updateQMirror)
                x.MovdXmmFromReg32(Reg.QXmm, RAX);

            x.Mov32(RCX, Reg.State, St.PendingQStatus);
            x.And32Imm(RCX, 0xC30);
            x.Mov32(RAX, Reg.Vu, Vu.STATUS);
            x.And32Imm(RAX, 0xFCF);
            x.Or32RegReg(RAX, RCX);
            x.MovMem32(Reg.Vu, Vu.STATUS, RAX);

            // Each STATUS instance on its own: the pairs write them as single dwords, which a
            // 16-byte load across them would wait on instead of forwarding from. One load and
            // one store each (two read-modify-writes of a dword chain through forwarding).
            for (int k = 0; k < 4; k++)
            {
                x.Mov32(RAX, Reg.Vu, Vu.StatusPipe + 4 * k);
                x.And32Imm(RAX, 0xFCF);
                x.Or32RegReg(RAX, RCX);
                x.MovMem32(Reg.Vu, Vu.StatusPipe + 4 * k, RAX);
            }

            x.MovMem32Imm32(Reg.State, St.PendingQValid, 0);
            x.Ret();
        }

        // ====================================================================
        //  FMAC read interlock, chain ABI: R10 is the pair. Returns EAX = exact
        //  stall cycles required now: stage0=>3, stage1=>2, stage2=>1, none=>0.
        // ====================================================================
        private static void EmitFmacHazardRoutine(X64Emitter x)
        {
            System.Collections.Generic.List<int>[] hits =
            {
                new System.Collections.Generic.List<int>(8),
                new System.Collections.Generic.List<int>(8),
                new System.Collections.Generic.List<int>(8),
            };

            for (int stage = 0; stage < 3; stage++)
            {
                x.Pextrd(R8, Reg.FmacXmm, (byte)stage);
                for (int half = 0; half < 2; half++)
                {
                    x.MovReg32Reg32(RAX, R8);
                    if (half == 1) x.Shr32Imm(RAX, 16);
                    x.And32Imm(RAX, 0x3FF);
                    x.Test32Imm(RAX, 0x200);
                    int noProducer = x.JzRel32Placeholder();

                    for (int reader = 0; reader < 4; reader++)
                    {
                        x.Mov32(RDX, Reg.Pair, Slot.Readers + reader * 4);
                        x.Test32Imm(RDX, 0x200);
                        int noReader = x.JzRel32Placeholder();
                        x.MovReg32Reg32(R9, RAX);
                        x.Xor32RegReg(R9, RDX);
                        x.Test32Imm(R9, 0x1F);
                        int otherRegister = x.JnzRel32Placeholder();
                        x.MovReg32Reg32(R9, RAX);
                        x.And32RegReg(R9, RDX);
                        x.Test32Imm(R9, 0x1E0);
                        hits[stage].Add(x.JnzRel32Placeholder());
                        x.PatchRel32(noReader, x.Position);
                        x.PatchRel32(otherRegister, x.Position);
                    }
                    x.PatchRel32(noProducer, x.Position);
                }
            }

            x.Xor32RegReg(RAX, RAX);
            x.Ret();
            for (int stage = 0; stage < 3; stage++)
            {
                int result = x.Position;
                for (int i = 0; i < hits[stage].Count; i++)
                    x.PatchRel32(hits[stage][i], result);
                x.MovReg32Imm32(RAX, 3 - stage);
                x.Ret();
            }
        }
    }
}
