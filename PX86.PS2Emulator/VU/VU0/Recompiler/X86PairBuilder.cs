using PX86;
using System;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;
using L = global::PX86.MicroLowerAsm.OpIndexes;
using U = global::PX86.MicroUpperAsm.OpIndexes;

namespace PX86.PS2Emulator.VU.VU0
{
    public static unsafe partial class VU0_JITx86
    {
        /// <summary>
        /// Builds the native block for one instruction pair. Returns false only if an
        /// emitter does not cover the pair, which is a recompiler bug the caller
        /// reports at publication time -- there is no other way to execute it.
        ///
        /// Block shape:
        ///     interlocks (FMAC RAW, FDIV/EFU single issue)
        ///     latch the branch and E-bit state this pair inherited
        ///     upper half, then lower half
        ///     record this pair's own E bit
        ///     advance one VU cycle through the shared routine
        ///     retire: bump the cycle register, pick the next pair, jump into it
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool EmitPair(X64Emitter x, in VU0.VU_ICacheEntry p,
            in VU0.VU_CD_ICacheEntry slot, int index, bool needsMacStatusFlags,
            int linearStallCycles, out int linearEntryOffset)
        {
            linearEntryOffset = 0;
            if (!SupportsUpper(p.UpperIndex))
                return false;
            if (!p.I_BIT && !SupportsLower(p.LowerIndex))
                return false;

            int upperWrite = UpperTarget(in p);
            int lowerWrite = p.I_BIT ? 0 : LowerTarget(in p);
            bool suppressLower = upperWrite != 0 && upperWrite == lowerWrite;
            bool discardLower = !p.I_BIT &&
                ((suppressLower && !LowerHasNonVectorSideEffect(p.LowerIndex)) ||
                 (p.UpperIndex == U.ASM_UPPER_CLIP && LowerWritesClip(p.LowerIndex)));
            // A lower VF operand needs a pre-pair snapshot only when this pair's upper
            // half overwrites that SAME source. Otherwise reading the architectural VF
            // directly after the upper half is identical and avoids VF->stack->VF traffic.
            bool lowerReadsFs = !p.I_BIT && !discardLower && LowerReadsFsSource(p.LowerIndex);
            bool lowerReadsFt = !p.I_BIT && !discardLower && LowerReadsFt(p.LowerIndex);
            bool snapshotFs = lowerReadsFs && upperWrite != 0 && upperWrite == p.L_FS;
            bool snapshotFt = lowerReadsFt && upperWrite != 0 && upperWrite == p.L_FT;
            bool lowerReadsClip = !p.I_BIT && !discardLower &&
                p.UpperIndex == U.ASM_UPPER_CLIP && LowerReadsClip(p.LowerIndex);

            // ---- CDI interlocks / entry specialization -----------------------
            // CDI keeps its interlocks inline in the pair block.  Do NOT route CDI
            // through the shared Smart-era StallCycle/FmacHazard CALL path: those
            // routines use frame-relative scratch and a CALL changes X64Reg.RSP by 8 bytes.
            // The original CDI path ages one exact cycle at a time through AdvanceCycle
            // and never changes the pair frame while reading/writing pair scratch.
            bool hasFmacReads = p.FmacRead0 != 0 || p.FmacRead1 != 0 || p.FmacRead2 != 0 || p.FmacRead3 != 0;

            // Generic entry is used by MSCAL/branches/arbitrary resume.  It must derive
            // the live hazard from the current FMAC pipe.
            if (hasFmacReads)
                EmitCdiFmacInterlock(x, in p, -1, false);
            if (!p.I_BIT && (LowerWritesQ(p.LowerIndex) || p.LowerIndex == L.ASM_LOWER_WAITQ))
                EmitPipeInterlock(x, St.QBusy);
            if (!p.I_BIT && (LowerWritesP(p.LowerIndex) || p.LowerIndex == L.ASM_LOWER_WAITP))
                EmitPipeInterlock(x, St.PBusy);

            // Full branch latch for a generic entry.  This is the only entry a branch
            // predecessor is ever linked to.
            x.Mov32(RAX, Reg.State, St.BranchPending);
            x.MovMem32(X64Reg.RSP, Reg.ScratchBranch, RAX);
            x.Mov32(RAX, Reg.State, St.BranchTarget);
            x.MovMem32(X64Reg.RSP, Reg.ScratchTarget, RAX);
            x.MovMem32Imm32(Reg.State, St.BranchPending, 0);
            int genericToCommon = x.JmpRel32Placeholder();

            // Hot straight-line entry.  The predecessor's linker only selects this entry
            // when that predecessor cannot create a branch delay, so there is no branch
            // state to fetch or clear.
            linearEntryOffset = x.Position;
            if (hasFmacReads)
                EmitCdiFmacInterlock(x, in p, linearStallCycles, true);
            if (!p.I_BIT && (LowerWritesQ(p.LowerIndex) || p.LowerIndex == L.ASM_LOWER_WAITQ))
                EmitPipeInterlock(x, St.QBusy);
            if (!p.I_BIT && (LowerWritesP(p.LowerIndex) || p.LowerIndex == L.ASM_LOWER_WAITP))
                EmitPipeInterlock(x, St.PBusy);
            x.MovMem32Imm32(X64Reg.RSP, Reg.ScratchBranch, 0);

            int pairBody = x.Position;
            x.PatchRel32(genericToCommon, pairBody);

            // Only a pair that raises E needs the inherited E state preserved.
            if (p.E_BIT)
            {
                x.Mov32(RAX, Reg.State, St.EndsAfterPair);
                x.MovMem32(X64Reg.RSP, Reg.ScratchEnd, RAX);
            }

            x.MovMem32Imm32(Reg.Vu, Vu.TPC, index);
            // No mid-pair fetch-pointer store: both retire paths below write Position,
            // nothing between here and them reads it (no emitter does -- only the
            // chain's entry block -- and AdvanceCycle is native), and every interlock
            // that can exit ran before this point, so a stall still resumes here.
            // Branch targets come from the pair index as an immediate, not from Position.

            // ---- operand snapshots the lower half needs ----------------------
            if (snapshotFs)
            {
                x.MovdquLoad(0, Reg.Vu, Vu.VF + p.L_FS * 16);
                x.MovdquStore(X64Reg.RSP, Reg.ScratchVf, 0);
            }
            if (snapshotFt)
            {
                x.Mov32(RAX, Reg.Vu, Vu.VF + p.L_FT * 16 + p.L_FTF * 4);
                x.MovMem32(X64Reg.RSP, Reg.ScratchFt, RAX);
            }

            // ---- the two halves ----------------------------------------------
            // A lower half that reads CLIP while this pair's upper half writes it has
            // to see the clipping history as it stood before the pair. Nothing the
            // upper CLIP reads is written by those lower ops -- they only touch a VI --
            // so issuing the lower half first gives it the pre-pair value exactly,
            // with none of the save-and-restore the interpreter needs.
            if (lowerReadsClip)
            {
                if (!EmitLower(x, in p, index, suppressLower, snapshotFs, snapshotFt))
                    return false;
                if (!EmitUpper(x, in p, needsMacStatusFlags))
                    return false;
            }
            else
            {
                if (!EmitUpper(x, in p, needsMacStatusFlags))
                    return false;

                if (p.I_BIT)
                {
                    // The lower word is an immediate float operand, not an instruction.
                    x.MovMem32Imm32(Reg.Vu, Vu.I, unchecked((int)p.LowerRaw));
                    x.MovMem32Imm32(Reg.Vu, Vu.IRaw, unchecked((int)p.LowerRaw));
                    x.MovReg32Imm32(RAX, unchecked((int)p.LowerRaw));
                    x.MovdXmmFromReg32(Reg.IXmm, RAX);
                }
                else if (!discardLower)
                {
                    if (!EmitLower(x, in p, index, suppressLower, snapshotFs, snapshotFt))
                        return false;
                }
            }

            if (p.E_BIT)
                x.MovMem32Imm32(Reg.State, St.EndsAfterPair, 1);

            // ---- one VU cycle -------------------------------------------------
            uint producer = p.FmacUpperWrite |
                ((!p.I_BIT && !discardLower && !suppressLower ? p.FmacLowerWrite : 0u) << 16);
            // INLINED, not called. The drain's loop-carried values live in the runtime
            // state now, so the only thing the CALL depth still bought was the drain's
            // 16-byte alignment, and the body puts that back itself when inlined (see the
            // SubRspImm32(8) around the drain call in EmitAdvanceCycleBody). What inlining
            // removes from every VU cycle: the CALL, the RET, the return address pushed and
            // popped with them, and the `mov eax, imm32` that handed the producer over --
            // inlined it is an immediate stored straight into the pipe head.
            EmitPairAdvanceCycleHot(x, unchecked((int)producer));

            // ---- pick the next pair -------------------------------------------
            // R11 carries the destination block and R10 its icache slot; both are
            // settled before any exit test, so a budget or a stop leaves the program
            // resumable at exactly the right pair.
            //
            // The straight-line link is this pair's own Next pointer. The program
            // cache owns that pointer: it is resolved when the block is compiled and
            // refreshed before the program starts, so a later upload landing on the
            // destination cannot leave this block jumping into replaced code.
            x.CmpMem32Imm8(X64Reg.RSP, Reg.ScratchBranch, 0);
            int taken = x.JnzRel32Placeholder();
            x.Mov64(R11, Reg.Pair, Slot.NextEntry);
            x.MovMem32Imm32(Reg.Vu, Vu.Position, (int)(slot.NextIndex * 2));
            x.Lea64(Reg.Pair, Reg.Cache, (int)slot.NextIndex * Slot.Size);
            int selected = x.JmpRel32Placeholder();

            x.PatchRel32(taken, x.Position);
            // The branch in flight lands now, so a branch parked behind it becomes the
            // one in flight for the next pair.
            x.CmpMem32Imm8(Reg.State, St.DelayBranchPending, 0);
            int noParked = x.JzRel32Placeholder();
            x.Mov32(RCX, Reg.State, St.DelayBranchTarget);
            x.MovMem32(Reg.State, St.BranchTarget, RCX);
            x.MovMem32Imm32(Reg.State, St.BranchPending, 1);
            x.MovMem32Imm32(Reg.State, St.DelayBranchPending, 0);
            x.PatchRel32(noParked, x.Position);

            x.Mov32(RAX, X64Reg.RSP, Reg.ScratchTarget);     // branch target, byte address
            x.MovReg32Reg32(RCX, RAX);
            x.Shr32Imm(RCX, 2);
            x.MovMem32(Reg.Vu, Vu.Position, RCX);
            x.Shr32Imm(RAX, 3);
            x.And32Imm(RAX, PairIndexMask);
            x.Imul64RegImm32(RAX, Slot.Size);
            x.MovReg64Reg64(Reg.Pair, Reg.Cache);
            x.Add64RegReg(Reg.Pair, RAX);
            // A branch target is an address the program computes, so it resolves
            // against whatever is published for that pair right now.
            x.Mov64(R11, Reg.Pair, Slot.Entry);
            x.PatchRel32(selected, x.Position);

            // ---- leave for work outside the VU core ----------------------------
            // Both of these run after the pair has completely retired, so the program
            // resumes at the following pair with nothing re-executed.
            // The M bit parks the program after this pair has retired. Running stays
            // set: it is the EE's macro gate that decides whether to continue, so the
            // chain only records it and leaves.
            if (p.M_BIT)
                EmitJumpToRoutine(x, Routine.MBitBreak);

            if (p.T_BIT || p.D_BIT)
            {
                // The bit only interrupts when FBRST has armed it.
                x.Mov32(RAX, Reg.Vu, Vu.FBRST);
                x.Test32Imm(RAX, p.T_BIT ? 0x800 : 0x400);
                int notArmed = x.JzRel32Placeholder();
                x.MovMem32Imm32(Reg.State, p.T_BIT ? St.TBitPending : St.DBitPending, 1);
                EmitJumpToRoutine(x, Routine.Interrupt);
                x.PatchRel32(notArmed, x.Position);
            }

            // ---- retire --------------------------------------------------------
            if (p.E_BIT)
                x.CmpMem32Imm8(X64Reg.RSP, Reg.ScratchEnd, 0);
            else
                x.CmpMem32Imm8(Reg.State, St.EndsAfterPair, 0);
            int ends = x.JnzRel32Placeholder();
            x.MovReg32Reg32(RAX, Reg.Limit);
            x.Sub32RegReg(RAX, Reg.Cycles);
            int spent = x.JleRel32Placeholder();
            x.JmpReg(R11);

            // A stop that came due on the same cycle the budget ran out is still a
            // stop: the program has already executed its last pair. The reason is
            // whatever is already published -- BudgetExpired from the entry block, or
            // XGKick if the per-cycle routine pulled the budget down to force a
            // paced GIF hand-off.
            x.PatchRel32(spent, x.Position);
            x.JmpReg(Reg.Exit);

            x.PatchRel32(ends, x.Position);
            EmitJumpToRoutine(x, Routine.FinishProgram);
            return true;
        }

        // One interlocked cycle with nothing issued.  The pair has not
        // retired, so a budget exit resumes at this same pair on the next invocation.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitStallOnce(X64Emitter x)
        {
            x.Xor32RegReg(RAX, RAX);
            EmitCallRoutine(x, Routine.AdvanceCycle);
            x.MovReg32Reg32(RAX, Reg.Limit);
            x.Sub32RegReg(RAX, Reg.Cycles);
            int within = x.JgRel32Placeholder();
            x.JmpReg(Reg.Exit);
            x.PatchRel32(within, x.Position);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitStallCycle(X64Emitter x, int retry)
        {
            x.Xor32RegReg(RAX, RAX);
            EmitCallRoutine(x, Routine.AdvanceCycle);
            x.MovReg32Reg32(RAX, Reg.Limit);
            x.Sub32RegReg(RAX, Reg.Cycles);
            int spent = x.JleRel32Placeholder();
            int again = x.JmpRel32Placeholder();
            x.PatchRel32(again, retry);
            x.PatchRel32(spent, x.Position);
            x.JmpReg(Reg.Exit);
        }

        // CDI FMAC RAW interlock.  A straight-line entry may use the compile-time
        // stall count calculated by AnalyzeProgramStalls; every other entry scans the
        // live three-stage FMAC pipe and consumes exactly 3/2/1 stall cycles.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitCdiFmacInterlock(X64Emitter x, in VU0.VU_ICacheEntry p,
            int linearStallCycles, bool straightLine)
        {
            if (straightLine && linearStallCycles >= 0)
            {
                for (int cycle = 0; cycle < linearStallCycles; cycle++)
                    EmitStallOnce(x);
                return;
            }

            // Maximum four grouped readers, each tested against two halves
            // of each of the three pipeline stages. No managed scratch arrays.
            Span<int> stagePatches = stackalloc int[3 * 8];
            Span<int> stageCounts = stackalloc int[3];
            stageCounts.Clear();
            Span<int> groupRegister = stackalloc int[4];
            Span<int> groupFields = stackalloc int[4];
            int groupCount = 0;
            for (int reader = 0; reader < 4; reader++)
            {
                uint rd = reader == 0 ? p.FmacRead0 : reader == 1 ? p.FmacRead1
                        : reader == 2 ? p.FmacRead2 : p.FmacRead3;
                if ((rd & 0x200u) == 0)
                    continue;

                int register = (int)(rd & 0x1Fu);
                int fields = (int)(rd & 0x1E0u);
                int existing = -1;
                for (int g = 0; g < groupCount; g++)
                    if (groupRegister[g] == register) { existing = g; break; }

                if (existing >= 0)
                    groupFields[existing] |= fields;
                else
                {
                    groupRegister[groupCount] = register;
                    groupFields[groupCount] = fields;
                    groupCount++;
                }
            }

            // VU0 keeps the live FMAC pipe in XMM9 for the whole CDI invocation.
            // Its architectural backing is RuntimeState.FmacPipeState (St.FmacPipe),
            // not the VU register file; do not use VU1's Vu.FmacPipe layout here.
            x.Pextrd(RAX, Reg.FmacXmm, 0);
            x.Pextrd(R8, Reg.FmacXmm, 1);
            x.Or32RegReg(RAX, R8);
            x.Pextrd(R8, Reg.FmacXmm, 2);
            x.Or32RegReg(RAX, R8);
            x.Test32Imm(RAX, 0x02000200);
            int pipeEmpty = x.JzRel32Placeholder();

            for (int stage = 0; stage < 3; stage++)
            {
                x.Pextrd(R8, Reg.FmacXmm, (byte)stage);
                x.Test32Imm(R8, 0x02000200);
                int stageEmpty = x.JzRel32Placeholder();

                for (int half = 0; half < 2; half++)
                {
                    x.MovReg32Reg32(RAX, R8);
                    if (half == 1) x.Shr32Imm(RAX, 16);
                    x.Test32Imm(RAX, 0x200);
                    int noProducer = x.JzRel32Placeholder();

                    x.MovReg32Reg32(R9, RAX);
                    x.And32Imm(R9, 0x1F);
                    for (int g = 0; g < groupCount; g++)
                    {
                        x.Cmp32Imm(R9, groupRegister[g]);
                        int otherRegister = x.JnzRel32Placeholder();
                        x.Test32Imm(RAX, groupFields[g]);
                        stagePatches[stage * 8 + stageCounts[stage]++] = x.JnzRel32Placeholder();
                        x.PatchRel32(otherRegister, x.Position);
                    }
                    x.PatchRel32(noProducer, x.Position);
                }
                x.PatchRel32(stageEmpty, x.Position);
            }

            int noStall = x.JmpRel32Placeholder();
            Span<int> stalled = stackalloc int[3];
            int stalledCount = 0;
            for (int stage = 0; stage < 3; stage++)
            {
                if (stageCounts[stage] == 0)
                    continue;
                int entry = x.Position;
                for (int i = 0; i < stageCounts[stage]; i++)
                    x.PatchRel32(stagePatches[stage * 8 + i], entry);
                for (int cycle = 3 - stage; cycle > 0; cycle--)
                    EmitStallOnce(x);
                stalled[stalledCount++] = x.JmpRel32Placeholder();
            }

            x.PatchRel32(noStall, x.Position);
            for (int i = 0; i < stalledCount; i++)
                x.PatchRel32(stalled[i], x.Position);
            x.PatchRel32(pipeEmpty, x.Position);
        }

        // FDIV and EFU are single issue: a second producer, or WAITQ/WAITP, holds
        // this pair until the corresponding pipe drains.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitPipeInterlock(X64Emitter x, int busyOffset)
        {
            int retry = x.Position;
            x.CmpMem32Imm8(Reg.State, busyOffset, 0);
            int idle = x.JleRel32Placeholder();
            EmitStallCycle(x, retry);
            x.PatchRel32(idle, x.Position);
        }

        // jmp qword ptr [R14 + slot] -- a terminal shared block, never returns.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitJumpToRoutine(X64Emitter x, int slot)
        {
            x.Code.Add(0x41); x.Code.Add(0xFF); x.Code.Add(0xA6);
            x.Code.AddI32(slot);
        }

        // ---------------------------------------------------------------------
        //  Result stores. XMM0 holds the value; the mask uses the VU's xyzw = 8/4/2/1
        //  encoding and VF00 is hardwired, so a write to it is dropped at compile time.
        // ---------------------------------------------------------------------
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void StoreVector(X64Emitter x, int target, int mask)
        {
            if (target == 0 || mask == 0)
                return;
            StoreVectorAt(x, Reg.Vu, Vu.VF + target * 16, mask);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void StoreVectorAt(X64Emitter x, X64Reg baseReg, int offset, int mask)
        {
            if (mask == 15)
            {
                x.MovdquStore(baseReg, offset, 0);
                return;
            }
            for (int lane = 0; lane < 4; lane++)
            {
                if ((mask & (8 >> lane)) == 0)
                    continue;
                if (lane == 0)
                {
                    x.MovdReg32FromXmm(RAX, 0);
                }
                else
                {
                    x.Pshufd(2, 0, (byte)(lane * 0x55));
                    x.MovdReg32FromXmm(RAX, 2);
                }
                x.MovMem32(baseReg, offset + lane * 4, RAX);
            }
        }
    }
}
