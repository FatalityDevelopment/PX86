using PX86;
using System;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.VU.VU0
{
    public static unsafe partial class VU0_JITx86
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
            // SyncX86 is a direct entrance into this chain image, not a trampoline
            // through RunX86Chain. It owns its running/re-entrancy gate and joins the
            // same prologue after deriving the EE->VU debt.
            int syncEntry = x.Position;
            x.MovReg64Imm64(R11, (long)_vu.runState);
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
            x.MovReg64Imm64(R11, (long)_vu.runState);
            x.Mov32(RDX, R11, St.Count);
            x.Sub32RegReg(RCX, RDX);
            // Clamp signed modular debt, not the unsigned clock values themselves.
            x.MovReg32Imm32(RDX, 0);
            x.Cmp32Imm(RCX, 0);
            x.Cmovl32RegReg(RCX, RDX);
            int budgetReady = x.JmpRel32Placeholder();

            int budgetEntry = x.Position;
            int sharedEntry = x.Position;
            x.PatchRel32(syncBudgetReady, sharedEntry);
            x.PatchRel32(budgetReady, sharedEntry);

            // The prologue is also reachable on its own with an explicit pair budget
            // in RCX, which is what FinishX86 and WaitX86 use: they have to run past
            // the EE's COUNT, because the EE is stalled on the macro that called them.
            // Both entries fall into EmitPrologue below, so the frame is built on
            // either path. Placing the derive AFTER the prologue would make
            // RunX86Pairs skip 5 pushes and a 200-byte frame that the epilogue
            // still unwinds -- 240 bytes of X64Reg.RSP corruption. It only uses volatile
            // registers, so running it before the frame exists is safe.

            EmitPrologue(x);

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
            x.MovReg64Imm64(Reg.Vu, (long)_vu.v0registers);
            x.MovReg64Imm64(Reg.State, (long)_vu.runState);

            // XMM6-XMM8 are nonvolatile under the Windows x64 ABI. Preserve the host
            // values once, then carry ACC/Q/I as fixed mirrors across every pair block.
            // Architectural memory is still updated at each producing instruction, so
            // managed/diagnostic consumers remain coherent; the mirrors only remove
            // repeated operand loads from hot arithmetic paths.
            x.MovdquStore(X64Reg.RSP, Reg.SavedAccXmm, Reg.AccXmm);
            x.MovdquStore(X64Reg.RSP, Reg.SavedQXmm, Reg.QXmm);
            x.MovdquStore(X64Reg.RSP, Reg.SavedIXmm, Reg.IXmm);
            x.MovdquStore(X64Reg.RSP, Reg.SavedFmacXmm, Reg.FmacXmm);
            x.MovdquLoad(Reg.AccXmm, Reg.Vu, Vu.ACC);
            x.MovdXmmFromMem32(Reg.QXmm, Reg.Vu, Vu.Q);
            x.MovdXmmFromMem32(Reg.IXmm, Reg.Vu, Vu.I);
            x.MovdquLoad(Reg.FmacXmm, Reg.State, St.FmacPipe);
            // This unit's clock IS the loop variable: it is loaded here, advanced once per
            // VU cycle, and stored back at the exit. Nothing levels it on the way in.
            x.Mov32(Reg.Cycles, Reg.State, St.Count);
            x.MovMem32Imm32(Reg.State, St.CyclesRan, 0);
            x.MovMem32(Reg.State, St.CycleLimit, Reg.Limit);   // unsigned invocation budget
            x.Add32RegReg(Reg.Limit, Reg.Cycles);              // transient wrapping COUNT target
            x.MovReg64Imm64(Reg.Cache, CacheBase.ToInt64());
            x.MovReg64Imm64(Reg.Data, DataBase.ToInt64());
            x.MovReg64Imm64(Reg.Routines, 0); int routineTableImm = x.Position - 8;
            x.MovReg64Imm64(Reg.Exit, 0); int exitImm = x.Position - 8;

            x.MovMem32Imm32(Reg.State, St.ExitReason, (int)ExitReason.BudgetExpired);

            // A run is not re-entrant: the GIF hand-off below reaches code that asks
            // VU0 to sync, and a sync entered from in there would land back at this
            // same entry. VU0 is already level with itself at that point, so the
            // inner call retires nothing and leaves the outer one's state alone.
            x.CmpMem32Imm8(Reg.State, St.InRun, 0);
            int reentered = x.JnzRel32Placeholder();
            x.MovMem32Imm32(Reg.State, St.InRun, 1);

            // ---------------- dispatch ----------------
            // Where the run resumes after anything that parks it mid-program.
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

            // InterpVU0::Execute clears the M-bit park state every time execution
            // actually resumes. Do the same here, after the no-budget/running/stalled
            // gates so a call which executes nothing does not consume the parked state.
            x.MovMem32Imm32(Reg.Vu, Vu.MBitBreak, 0);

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
            x.MovMem32Imm32(Reg.State, St.Running, 0);
            x.MovMem32Imm32(Reg.State, St.ExitReason, (int)ExitReason.Stopped);
            // Managed finish flushes/clears the architectural pipelines, so publish the
            // resident FMAC pipe before crossing that boundary.
            x.MovdquStore(Reg.State, St.FmacPipe, Reg.FmacXmm);
            EmitCallRoutine(x, Routine.ManagedFinish);
            int stopToExit = x.JmpRel32Placeholder();

            // M bit: the pair has executed and the program parks here. Running stays
            // set -- the EE's macro gate reads mBitBreak and decides whether to let it
            // continue, so nothing about the program is torn down.
            int mBitBlock = x.Position;
            x.MovMem32Imm32(Reg.Vu, Vu.MBitBreak, 1);
            x.MovMem32Imm32(Reg.State, St.ExitReason, (int)ExitReason.MBitBreak);
            int mBitToExit = x.JmpRel32Placeholder();

            // T or D bit: the pair has executed and the program stops here.
            int interruptBlock = x.Position;
            x.MovMem32Imm32(Reg.State, St.Running, 0);
            x.MovMem32Imm32(Reg.State, St.ExitReason, (int)ExitReason.Interrupt);
            x.MovdquStore(Reg.State, St.FmacPipe, Reg.FmacXmm);
            EmitCallRoutine(x, Routine.ManagedInterrupt);
            int interruptToExit = x.JmpRel32Placeholder();

            // ---------------- exit ----------------
            int exitBlock = x.Position;
            x.PatchRel32(noBudget, exitBlock);
            x.PatchRel32(stalled, exitBlock);
            x.PatchRel32(stopToExit, exitBlock);
            x.PatchRel32(mBitToExit, exitBlock);
            x.PatchRel32(interruptToExit, exitBlock);
            // Nothing to run this invocation: the budget is simply untouched.
            x.PatchRel32(notRunning, exitBlock);

            x.Mov32(RAX, Reg.Vu, Vu.Position);
            x.Shr32Imm(RAX, 1);
            x.And32Imm(RAX, PairIndexMask);
            x.MovMem32(Reg.Vu, Vu.TPC, RAX);
            x.MovMem32Imm32(Reg.State, St.InRun, 0);

            // Count is the absolute VU0 time actually reached. Budget expiry reaches the
            // target naturally because Reg.Cycles == Reg.Limit. M-bit/stall exits can
            // return while Running is still set; in that case publish only Reg.Cycles so
            // the unspent EE/VU synchronization debt survives for the next invocation.
            // A fully stopped program is different: ManagedFinish/ManagedInterrupt already
            // leveled Count to the current EE clock so a future program inherits no debt.
            x.CmpMem32Imm8(Reg.State, St.Running, 0);
            int stoppedClockAlreadySettled = x.JzRel32Placeholder();
            x.MovMem32(Reg.State, St.Count, Reg.Cycles);
            x.PatchRel32(stoppedClockAlreadySettled, x.Position);

            // The FMAC pipe is a native register mirror while Running. Materialize it only
            // when the run actually returns; a stopped program has already let
            // FinishNativeProgram establish the final cleared pipeline state.
            x.CmpMem32Imm8(Reg.State, St.Running, 0);
            int stoppedFmacAlreadySettled = x.JzRel32Placeholder();
            x.MovdquStore(Reg.State, St.FmacPipe, Reg.FmacXmm);
            x.PatchRel32(stoppedFmacAlreadySettled, x.Position);

            // Reported separately: what actually retired, which is still Cycles minus where
            // this run started.
            x.MovReg32Reg32(RAX, Reg.Cycles);
            x.Sub32RegReg(RAX, Reg.Limit);
            x.Add32(RAX, Reg.State, St.CycleLimit);
            x.MovMem32(Reg.State, St.CyclesRan, RAX);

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
            x.Mov32(RDX, X64Reg.RSP, MxcsrSaved);
            x.MovReg64Imm64(R11, PX86.PS2Emulator.EE.JITx86.EeThreadMxcsrAddress);
            x.MovMem32(R11, 0, RDX);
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

            int finishEntry = x.Position;
            EmitFinishRoutine(x, false, out int finishTargetImm);

            int waitEntry = x.Position;
            EmitFinishRoutine(x, true, out int waitTargetImm);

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
            // Conversion scales and integer masks are immutable native-image data.
            // Emitted instructions consume them directly as SSE memory operands instead
            // of rebuilding a broadcast constant in scratch registers every time.
            uint[] conversionConstants =
            {
                0x41800000u, // 2^4
                0x45800000u, // 2^12
                0x47000000u, // 2^15
                0x3D800000u, // 2^-4
                0x39800000u, // 2^-12
                0x38000000u, // 2^-15
            };
            foreach (uint bits in conversionConstants)
                for (int lane = 0; lane < 4; lane++) x.Code.AddI32(unchecked((int)bits));
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0x7FFFFFFF);
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0x4EFFFFFF);
            // ConstAlign: the FMAC adder alignment vectors.
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0x7F800000);
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0x0C000000);
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(unchecked((int)0xBF800000u));
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0);

            // The chain has a Windows x64 prologue/unwind record. Copy directly
            // from the live VU0 emitter into the native executable slab.
            IntPtr baseAddress = JITx86ExecutableMemory.Allocate(x, x.Position);
            JITx86ExecutableMemory.NameRegionLabels(baseAddress, "VU0 chain",
                new[] { "sync", "run", "budget/shared entry", "dispatch", "stop", "mbit", "interrupt", "exit",
                        "teardown", "syncIdle", "AdvanceCycle", "AdvanceSpecial", "AdvanceBurst", "StallSpan",
                        "CommitQ", "FmacHazard", "finish", "wait", "table/constants" },
                new[] { syncEntry, runEntry, budgetEntry, dispatch, stopBlock, mBitBlock, interruptBlock, exitBlock,
                        teardown, syncIdleReturn, advanceCycle, advanceSpecial, advanceBurst, stallSpan,
                        commitQ, fmacHazard, finishEntry, waitEntry, table });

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
            *(long*)(baseAddress + table + Routine.MBitBreak) = baseAddress + mBitBlock;
            *(long*)(baseAddress + table + Routine.Interrupt) = baseAddress + interruptBlock;
            *(long*)(baseAddress + table + Routine.ManagedFinish) = (long)(delegate* unmanaged[Cdecl]<void>)&NativeFinishProgram;
            *(long*)(baseAddress + table + Routine.ManagedInterrupt) = (long)(delegate* unmanaged[Cdecl]<void>)&NativeRaiseInterrupt;

            // Resolve the COUNT source used independently by RunX86Chain and SyncX86.
            *(long*)(baseAddress + syncEeCountImm) = EeSyncCounterAddress();
            *(long*)(baseAddress + eeCountImm) = EeSyncCounterAddress();
            *(long*)(baseAddress + finishTargetImm) = baseAddress + budgetEntry;
            *(long*)(baseAddress + waitTargetImm) = baseAddress + budgetEntry;

            // The only two entry points reachable from outside native code.
            _vu.RunX86Chain = (delegate* unmanaged<int>)(baseAddress + runEntry);
            _vu.RunX86Pairs = (delegate* unmanaged<uint, int>)(baseAddress + budgetEntry);
            _vu.SyncX86 = (delegate* unmanaged<int>)(baseAddress + syncEntry);
            _vu.FinishX86 = (delegate* unmanaged<int>)(baseAddress + finishEntry);
            _vu.WaitX86 = (delegate* unmanaged<int>)(baseAddress + waitEntry);

        }

        internal const int PairIndexMask = 511;
        private const int MxcsrSaved = 88;
        private const int MxcsrChain = 92;

        // Address of the EE's CP0 COUNT. What VU0 owes the EE is COUNT minus its own
        // clock, so this is the only EE-side thing the chain has to reach; the counter
        // that used to live here accumulated the same number one instruction at a time.
        private static long EeSyncCounterAddress()
        {
            PX86.PS2Emulator.EE.EE ee = _vu.Cpu;
            if (ee == null || ee.runState == null)
                return 0;
            return (long)(ee.CPr + 9);
        }

        // ====================================================================
        //  SyncX86: take the cycles VU0 owes the EE, clear the counter and run
        //  them. Tail-jumps into the chain entry, so the caller's RET goes
        //  straight back out of the chain with the cycle count in EAX.
        // ====================================================================
        // ====================================================================
        //  FinishX86 / WaitX86: run VU0 to the end of its microprogram.
        //
        //  These are what the EE's macro gate calls when VU0 is native, so they are
        //  emitted code all the way down -- the loop, the test and the re-entry are
        //  native, and nothing crosses into managed code except the chain's own stop
        //  terminal, which has to tell VIF the program ended.
        //
        //  Windows ABI: X64Reg.RSP is 8 past a boundary on entry, so the 40-byte frame both
        //  realigns it and provides the callee's home area.
        // ====================================================================
        private static void EmitFinishRoutine(X64Emitter x, bool stopOnMBit, out int targetImm)
        {
            x.SubRspImm32(40);

            x.MovReg64Imm64(R11, (long)_vu.runState);
            x.CmpMem32Imm8(R11, St.Running, 0);
            int done = x.JzRel32Placeholder();

            x.Mov32(RAX, R11, St.Count);
            x.MovMem32(X64Reg.RSP, 32, RAX);
            int alreadyParked = -1;
            if (stopOnMBit)
            {
                x.MovReg64Imm64(R11, (long)_vu.v0registers);
                x.Xor32RegReg(RAX, RAX);
                x.CmpMem32Imm8(R11, Vu.MBitBreak, 0);
                alreadyParked = x.JnzRel32Placeholder();
            }

            // One bounded slice only. VU0 microcode may legitimately poll state
            // which changes outside this call. An unbounded native while(Running)
            // therefore turns a guest wait into a host deadlock. EAX=1 tells the
            // EE macro gate to yield and retry the unretired macro next tick.
            x.MovReg32Imm32(RCX, 2048);
            x.MovReg64Imm64(R11, 0); targetImm = x.Position - 8;
            x.CallReg(R11);

            if (alreadyParked >= 0)
                x.PatchRel32(alreadyParked, x.Position);
            // EAX is elapsed VU time. The stop callback may have rebased Count,
            // so derive the reached clock from the saved start, not that field.
            x.Add32(RAX, X64Reg.RSP, 32);
            x.MovReg64Imm64(RDX, EeSyncCounterAddress());
            x.Mov32(RCX, RDX, 0);
            x.MovReg32Reg32(R8, RAX);
            x.Sub32RegReg(R8, RCX);
            x.Cmp32Imm(R8, 0);
            int eeAlreadyCaughtUp = x.JleRel32Placeholder();
            x.MovMem32(RDX, 0, RAX);
            x.MovReg32Reg32(RCX, RAX);
            x.PatchRel32(eeAlreadyCaughtUp, x.Position);

            x.MovReg64Imm64(R11, (long)_vu.runState);
            x.CmpMem32Imm8(R11, St.Running, 0);
            int stillRunning = x.JnzRel32Placeholder();
            x.MovMem32(R11, St.Count, RCX);
            int stopped = x.JmpRel32Placeholder();
            x.PatchRel32(stillRunning, x.Position);

            int parked = -1;
            if (stopOnMBit)
            {
                x.MovReg64Imm64(R11, (long)_vu.v0registers);
                x.CmpMem32Imm8(R11, Vu.MBitBreak, 0);
                parked = x.JnzRel32Placeholder();
            }

            x.MovReg32Imm32(RAX, 1);
            int returnResult = x.JmpRel32Placeholder();

            int success = x.Position;
            x.PatchRel32(done, success);
            x.PatchRel32(stopped, success);
            if (parked >= 0)
                x.PatchRel32(parked, success);
            x.Xor32RegReg(RAX, RAX);

            int ret = x.Position;
            x.PatchRel32(returnResult, ret);
            x.AddRspImm32(40);
            x.Ret();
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
        private static void EmitAdvanceCycleBody(X64Emitter x, int producerImmediate,
            bool asRoutine)
        {
            // FMAC pipe is resident in XMM9 for the whole native invocation. Aging one
            // cycle is exactly a 4-byte packed shift: [s0,s1,s2,s3] -> [0,s0,s1,s2].
            // Insert the newly-issued producer into lane 0 without touching memory.
            x.Pslldq(Reg.FmacXmm, 4);
            if (producerImmediate >= 0)
            {
                x.MovReg32Imm32(RAX, producerImmediate);
                x.Pinsrd(Reg.FmacXmm, RAX, 0);
            }
            else
            {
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
            // and every reader already scans the four live slots first. Same candidate
            // set, same answer, off the per-pair path entirely.

            // One VU cycle -- a retired pair OR a stall. Both count, because the budget
            // this is measured against is what the old vuSyncCycles counter handed to
            // Run(), and Run()'s loop bound was incremented on stall cycles too. A stall
            // therefore costs the run one of its cycles, exactly as before.
            x.PatchRel32(nothingSpecial, x.Position);

            x.Add64Imm(Reg.Cycles, 1);

            if (asRoutine)
                x.Ret();
        }


        // Hot issued-pair cycle.  The common case keeps only the FMAC shift, flag clock,
        // a three-load special-state gate and the cycle increment in the pair block.
        // Rare Q/P/VI work lives once in AdvanceSpecial.  A stall still uses the full
        // AdvanceCycle routine because it is already out-of-line.
        private static void EmitPairAdvanceCycleHot(X64Emitter x, int producerImmediate)
        {
            x.Pslldq(Reg.FmacXmm, 4);
            x.MovReg32Imm32(RAX, producerImmediate);
            x.Pinsrd(Reg.FmacXmm, RAX, 0);
            x.AddMem64Imm8(Reg.Vu, Vu.FlagCycle, 1);

            x.Mov64(RAX, Reg.State, St.WaitForQ);
            x.Or64(RAX, Reg.State, St.QBusy);
            x.Or64(RAX, Reg.State, St.VIBackupCycles);
            int ordinary = x.JzRel32Placeholder();
            EmitCallRoutine(x, Routine.AdvanceSpecial);
            x.PatchRel32(ordinary, x.Position);
            x.Add64Imm(Reg.Cycles, 1);
        }

        // Cold half of one issued-pair cycle.  This routine DOES NOT advance FMAC,
        // FlagCycle or Reg.Cycles; the pair has already done the common work before
        // calling it.  Consequently moving this code out of the pair does not change
        // a single architectural cycle boundary.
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

            // FMAC pipe is resident in XMM9. A no-issue stall ages it by N dwords.
            // PSLLDQ zero-fills the vacated producer stages, so 1..3 cycles are one
            // instruction; >=4 cycles empties the four-stage pipe completely.
            x.Cmp32Imm(RCX, 4);
            int shortFmac = x.JlRel32Placeholder();
            x.PxorXmm(Reg.FmacXmm, Reg.FmacXmm);
            int fmacDoneJump = x.JmpRel32Placeholder();

            x.PatchRel32(shortFmac, x.Position);
            x.MovReg32Reg32(RAX, RCX);
            x.Shl32Imm(RAX, 2);
            // Runtime shift count is only 4/8/12 here. Select the three single-uop
            // immediate forms; this path is cold compared with issued pairs.
            x.Cmp32Imm(RAX, 4);
            int notOne = x.JnzRel32Placeholder();
            x.Pslldq(Reg.FmacXmm, 4);
            int oneDone = x.JmpRel32Placeholder();
            x.PatchRel32(notOne, x.Position);
            x.Cmp32Imm(RAX, 8);
            int notTwo = x.JnzRel32Placeholder();
            x.Pslldq(Reg.FmacXmm, 8);
            int twoDone = x.JmpRel32Placeholder();
            x.PatchRel32(notTwo, x.Position);
            x.Pslldq(Reg.FmacXmm, 12);

            int fmacDone = x.Position;
            x.PatchRel32(fmacDoneJump, fmacDone);
            x.PatchRel32(oneDone, fmacDone);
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
        // exact number of elapsed VU cycles required.  VU0 has no PATH1 side effect, so
        // the span can always use the native burst helper.
        private static void EmitStallSpanRoutine(X64Emitter x)
        {
            x.Cmp32Imm(RCX, 0);
            int empty = x.JleRel32Placeholder();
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
        private static void EmitCommitQRoutine(X64Emitter x)
        {
            x.Mov32(RAX, Reg.State, St.PendingQ);
            x.MovMem32(Reg.Vu, Vu.Q, RAX);
            x.MovdXmmFromReg32(Reg.QXmm, RAX);

            x.Mov32(RCX, Reg.State, St.PendingQStatus);
            x.And32Imm(RCX, 0xC30);
            x.Mov32(RAX, Reg.Vu, Vu.STATUS);
            x.And32Imm(RAX, 0xFCF);
            x.Or32RegReg(RAX, RCX);
            x.MovMem32(Reg.Vu, Vu.STATUS, RAX);

            x.MovdquLoad(0, Reg.Vu, Vu.StatusPipe);
            x.MovReg32Imm32(RDX, 0xFCF);
            x.MovdXmmFromReg32(1, RDX);
            x.Pshufd(1, 1, 0x00);
            x.PandXmm(0, 1);
            x.MovdXmmFromReg32(1, RCX);
            x.Pshufd(1, 1, 0x00);
            x.PorXmm(0, 1);
            x.MovdquStore(Reg.Vu, Vu.StatusPipe, 0);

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
