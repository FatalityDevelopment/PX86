using PX86;
using MicroUpperAsm = global::PX86.MicroUpperAsm;
using MicroLowerAsm = global::PX86.MicroLowerAsm;
using MacroAsm = global::PX86.MacroAsm;
using PX86.PS2Emulator.HWController;
using PX86.PS2Emulator.Memory;

using LowerOp = global::PX86.MicroLowerAsm.OpIndexes;
using UpperOp = global::PX86.MicroUpperAsm.OpIndexes;
using MacroOp = global::PX86.OpIndexes;

namespace PX86.PS2Emulator.VU.VU0
{
    public unsafe partial class VU0
    {
        public EE.EE Cpu;

        public static VU0 instance;
        public bool StopOnEndOfCodeMemory = false;
        internal uint VpuStat => v0registers->VPU_STAT;

        internal void QueueXgkick(uint qwordAddress)
        {
            // VU0 has no PATH1 connection to GIF. XGKICK is a no-op on VU0.
        }

        public void StartMicro(uint byteAddress)
        {
            Position = (int)(byteAddress & 0x0FFFu);
            v0registers->TPC = (byteAddress >> 3) & 0x1FFu;

            // After Position: smartV2 resolves the entry of the pair the program starts at.
            PX86.PS2Emulator.HWController.Vif.PrepareVu0Program(this);

            // A launch starts owing nothing. Levelled HERE rather than only in
            // Vif.StartVuMicro so every caller gets it, the way VU1.StartMicro does.
            runState->Count = Cpu.CPr[9];

            Running = true;
            Stalled = false;
            MacroPipeClockValid = 0;
            FmacPipeState = default;
            BranchPending = false;
            DelayBranchPending = false;
            DelayBranchTarget = 0;
            EBitPending = false;
            TBitPending = false;
            DBitPending = false;
            v0registers->VPU_STAT = (v0registers->VPU_STAT & ~0xFFu) | 0x01u;

            FillFlagPipe(v0registers->MAC, v0registers->STATUS & 0xC0u);
        }

        public void ResumeMicro()
        {
            // MSCNT CONTINUES the current microprogram -- it must NOT reset in-flight
            // execution state. The E-bit is a DEFERRED stop: executing the E-bit
            // instruction sets EBitPending and the halt fires on the NEXT pair.
            v0registers->TPC = (v0registers->position >> 1) & 0x1FFu;

            // Level the clock with the EE. The old vuSyncCycles counter was incremented
            // only while the unit was Running, so time spent stopped was never owed. The
            // clock model expresses that same rule as "level at every not-running ->
            // running transition" -- and MSCNT is one. Without this the unit resumes owing
            // every EE instruction retired while it sat stopped and executes the whole
            // backlog at once, straight past whatever VIF has unpacked so far.
            runState->Count = Cpu.CPr[9];

            // The pipe drained when the program stopped; what the EE's macros left in MAC,
            // STATUS and CLIP since is what the program reads.
            if (!Running)
                FillFlagPipe(v0registers->MAC, v0registers->STATUS);

            Running = true;
            Stalled = false;
            MacroPipeClockValid = 0;
            v0registers->VPU_STAT = (v0registers->VPU_STAT & ~0xFFu) | 0x01u;
        }
        public void SyncCycles(uint cycles)
        {
            if (!Running || unchecked((int)cycles) <= 0)
                return;

            uint startCount = runState->Count;
            uint targetCount = unchecked(startCount + cycles);
            Run(cycles);

            // Count is the absolute VU0 time actually reached. If the microprogram
            // stopped completely, any remainder of this EE-side sync window is no
            // longer debt for a future program, so level to the requested target.
            // If it returned early while still Running (M-bit/stall/etc.), preserve
            // the unspent debt by advancing only by the cycles that really retired.
            if (!Running)
                runState->Count = targetCount;


        }

        // Consumer-side sync for the non-macro consumers of VU0 state (VIF0 commands and
        // VU0-memory writes, SPR windows): bring VU0 level with the EE, then the consumer
        // observes/acts. Macros do the same inline against CPr[9] and Count.
        public static unsafe void SyncToEe()
        {
            VU0 vu0 = instance;
            if (!vu0.Running)
                return;

            EE.EE ee = vu0.Cpu;
            vu0.SyncCycles(unchecked(ee.CPr[9] - vu0.runState->Count));
        }

        private const uint FinishYieldBudget = 4096u;
        public const int MacroInterlockPending = 1;

        public bool FinishProgram(EE.EE cpu, bool stopOnMBit = false)
        {
            if (!Running)
                return true;

            // The EE is stalled on this interlock. Pay only the VU time beyond its
            // current clock, including an already-reached M-bit, before resuming it.
            if (!stopOnMBit || v0registers->mBitBreak == 0)
                Run(FinishYieldBudget);
            uint reached = runState->Count;
            if (unchecked((int)(reached - cpu.CPr[9])) > 0)
                cpu.CPr[9] = reached;
            if (!Running)
                runState->Count = cpu.CPr[9];
            return !Running || (stopOnMBit && v0registers->mBitBreak != 0);
        }

        public bool startRec;

        public unsafe uint Run(uint cycles, SessionRecorder? sRec = null, bool sRecLoopMode = false, bool sRecAllowInts = true)
        {
            if (cycles == 0)
                return 0;

            if (!Running || Stalled)
                return 0;

            if (CodeMem == null)
                return 0;

            // Micro execution advances the shared VU0 hardware pipeline directly, so a
            // macro-mode EE COUNT timestamp is no longer the authority while Running.
            MacroPipeClockValid = 0;

            uint ran = 0;

            v0registers->mBitBreak = 0;

            while (ran < cycles)
            {
                if (!Running || Stalled)
                    break;

                // WAITQ/WAITP stall issue until the pending FDIV/EFU result is visible.
                // The instruction that armed the wait has already retired; consume only
                // VU issue slots here while advancing the corresponding pipelines.
                if ((WaitForQ && QBusyCycles > 0) || (WaitForP && PBusyCycles > 0))
                {
                    AdvancePipeline(1);
                    ran++;
                    continue;
                }

                WaitForQ = false;
                WaitForP = false;

                uint pos = v0registers->position;
                v0registers->TPC = (pos >> 1) & 0x1FFu;

                if ((pos + 1) >= CodeMem.Length)
                {
                    if (StopOnEndOfCodeMemory)
                    {
                        FlushMicroPipelines();
                        Running = false;
                        System.Threading.Interlocked.And(ref v0registers->VPU_STAT, ~0x1u);
                        Vif.NotifyVuMicroStopped(0);
                        EBitPending = false;
                        TBitPending = false;
                        DBitPending = false;
                        BranchPending = false;
                        BranchTarget = 0;
                        DelayBranchPending = false;
                        DelayBranchTarget = 0;
                        BranchDelaySlotActive = false;
                        BranchDelaySlotTarget = 0;
                        break;
                    }

                    pos &= (uint)(CodeMem.Length - 1);
                    v0registers->position = pos;
                }

                bool applyBranchAfterThisPair = BranchPending;
                uint branchTargetAfterThisPair = BranchTarget;
                if (applyBranchAfterThisPair)
                    BranchPending = false;
                BranchDelaySlotActive = applyBranchAfterThisPair;
                BranchDelaySlotTarget = branchTargetAfterThisPair;
                bool stopAfterThisPair = EBitPending;

                CurrentInstructionPosition = (int)(pos << 2);

                uint lower = CodeMem[pos + 0];
                uint upper = CodeMem[pos + 1];

                ulong raw64 = ((ulong)upper << 32) | lower;

                ref VU_ICacheEntry ic = ref VU_ICache[pos >> 1];

                if (!ic.Valid || ic.u64 != raw64)
                {
                    int lowerIndex = MicroLowerAsm.Fetch(lower);
                    int upperIndex = MicroUpperAsm.Fetch(upper);

                    FetchLowerRegsCached(lower, lowerIndex, ref ic);
                    FetchUpperRegsCached(upper, upperIndex, ref ic);
                    BuildFmacMetadata(ref ic);

                    ic.u64 = raw64;
                    ic.Valid = true;


                }

                // VF results retire through the four-cycle FMAC pipeline. If this pair
                // reads a VF field still in flight, hold the same micro-PC and consume a
                // VU cycle while the independent pipelines advance. VF00 is never
                // interlocked and XYZW fields are checked independently.
                if (HasFmacReadHazard(ref ic))
                {
                    if (applyBranchAfterThisPair)
                    {
                        BranchPending = true;
                        BranchTarget = branchTargetAfterThisPair;
                    }
                    BranchDelaySlotActive = false;
                    AdvancePipeline(1);
                    ran++;
                    continue;
                }

                if (!ic.I_BIT &&
                    (((LowerWritesQ(ic.LowerIndex) || ic.LowerIndex == LowerOp.ASM_LOWER_WAITQ) && QBusyCycles > 0) ||
                     ((LowerWritesP(ic.LowerIndex) || ic.LowerIndex == LowerOp.ASM_LOWER_WAITP) && PBusyCycles > 0)))
                {
                    if (applyBranchAfterThisPair)
                    {
                        BranchPending = true;
                        BranchTarget = branchTargetAfterThisPair;
                    }
                    BranchDelaySlotActive = false;
                    AdvancePipeline(1);
                    ran++;
                    continue;
                }


                if (sRec != null)
                {
                    sRec.Tick(1, pos << 2, lower, upper);
                    if (startRec)
                    {
                        sRec.Start(sRecLoopMode, sRecAllowInts, pos << 2, lower, upper);
                        if (sRec.LimitReached())
                        {
                            sRec.Reset();
                            startRec = false;
                        }
                    }
                    else if (sRec.IsRecording)
                    {
                        sRec.Stop(1);
                        sRec.Reset();
                    }
                }

                v0registers->position = pos + 2;

                int upperWrite = UpperVectorWrite(ic.UpperIndex, ref ic);
                int lowerWrite = !ic.I_BIT ? LowerVectorWrite(ic.LowerIndex, ref ic) : 0;
                bool suppressLowerVectorWrite = !ic.I_BIT && upperWrite != 0 && upperWrite == lowerWrite;
                bool discardLower = !ic.I_BIT &&
                    ((suppressLowerVectorWrite && !LowerHasNonVectorSideEffect(ic.LowerIndex)) ||
                     (ic.UpperIndex == UpperOp.ASM_UPPER_CLIP && LowerWritesClip(ic.LowerIndex)));
                bool restoreUpperWriteForLower = false;
                Vector4 upperWrittenValue = default;
                Vector4 oldUpperWriteValue = default;
                bool restoreClipForLower = !ic.I_BIT && !discardLower &&
                    ic.UpperIndex == UpperOp.ASM_UPPER_CLIP &&
                    LowerReadsClip(ic.LowerIndex);
                uint oldClip = 0;
                uint oldClip0 = 0, oldClip1 = 0, oldClip2 = 0, oldClip3 = 0;
                long oldClipReady0 = 0, oldClipReady1 = 0, oldClipReady2 = 0, oldClipReady3 = 0;
                int oldNextClipWrite = 0;
                uint newClip = 0;
                uint newClip0 = 0, newClip1 = 0, newClip2 = 0, newClip3 = 0;
                long newClipReady0 = 0, newClipReady1 = 0, newClipReady2 = 0, newClipReady3 = 0;
                int newNextClipWrite = 0;

                if (!ic.I_BIT && !discardLower && upperWrite != 0 && ic.LowerExec != null)
                {
                    int lowerRead0 = LowerVectorRead0(ic.LowerIndex, ref ic);
                    int lowerRead1 = LowerVectorRead1(ic.LowerIndex, ref ic);
                    restoreUpperWriteForLower = upperWrite == lowerRead0 || upperWrite == lowerRead1;
                    if (restoreUpperWriteForLower)
                        oldUpperWriteValue = v0registers->VF[upperWrite];
                }

                if (restoreClipForLower)
                {
                    oldClip = v0registers->CLIP;
                    oldClip0 = v0registers->clipFlagPipe[0];
                    oldClip1 = v0registers->clipFlagPipe[1];
                    oldClip2 = v0registers->clipFlagPipe[2];
                    oldClip3 = v0registers->clipFlagPipe[3];
                    oldClipReady0 = v0registers->clipReadyCycle[0];
                    oldClipReady1 = v0registers->clipReadyCycle[1];
                    oldClipReady2 = v0registers->clipReadyCycle[2];
                    oldClipReady3 = v0registers->clipReadyCycle[3];
                    oldNextClipWrite = v0registers->nextClipWrite;
                }

                if (ic.UpperExec != null)
                    ic.UpperExec(this, ref ic);

                if (ic.I_BIT)
                {
                    v0registers->IRaw = lower;
                    FConvert.ui = lower;
                    v0registers->I = FConvert.f;
                }

                if (!ic.I_BIT && !discardLower && ic.LowerExec != null)
                {
                    SuppressLowerVectorWrite = suppressLowerVectorWrite;
                    if (restoreUpperWriteForLower)
                    {
                        upperWrittenValue = v0registers->VF[upperWrite];
                        v0registers->VF[upperWrite] = oldUpperWriteValue;
                    }
                    if (restoreClipForLower)
                    {
                        newClip = v0registers->CLIP;
                        newClip0 = v0registers->clipFlagPipe[0];
                        newClip1 = v0registers->clipFlagPipe[1];
                        newClip2 = v0registers->clipFlagPipe[2];
                        newClip3 = v0registers->clipFlagPipe[3];
                        newClipReady0 = v0registers->clipReadyCycle[0];
                        newClipReady1 = v0registers->clipReadyCycle[1];
                        newClipReady2 = v0registers->clipReadyCycle[2];
                        newClipReady3 = v0registers->clipReadyCycle[3];
                        newNextClipWrite = v0registers->nextClipWrite;
                        v0registers->CLIP = oldClip;
                        v0registers->clipFlagPipe[0] = oldClip0;
                        v0registers->clipFlagPipe[1] = oldClip1;
                        v0registers->clipFlagPipe[2] = oldClip2;
                        v0registers->clipFlagPipe[3] = oldClip3;
                        v0registers->clipReadyCycle[0] = oldClipReady0;
                        v0registers->clipReadyCycle[1] = oldClipReady1;
                        v0registers->clipReadyCycle[2] = oldClipReady2;
                        v0registers->clipReadyCycle[3] = oldClipReady3;
                        v0registers->nextClipWrite = oldNextClipWrite;
                    }

                    ic.LowerExec(this, ref ic);
                    SuppressLowerVectorWrite = false;

                    if (restoreUpperWriteForLower)
                        v0registers->VF[upperWrite] = upperWrittenValue;
                    if (restoreClipForLower)
                    {
                        v0registers->CLIP = newClip;
                        v0registers->clipFlagPipe[0] = newClip0;
                        v0registers->clipFlagPipe[1] = newClip1;
                        v0registers->clipFlagPipe[2] = newClip2;
                        v0registers->clipFlagPipe[3] = newClip3;
                        v0registers->clipReadyCycle[0] = newClipReady0;
                        v0registers->clipReadyCycle[1] = newClipReady1;
                        v0registers->clipReadyCycle[2] = newClipReady2;
                        v0registers->clipReadyCycle[3] = newClipReady3;
                        v0registers->nextClipWrite = newNextClipWrite;
                    }
                }
                BranchDelaySlotActive = false;

                uint fmacStage = PackFmacStage(
                    ic.FmacUpperWrite,
                    (!ic.I_BIT && !discardLower && !suppressLowerVectorWrite) ? ic.FmacLowerWrite : 0u);
                AdvancePipeline(1);
                IssueFmacStage(fmacStage);

                ran++;

                if (applyBranchAfterThisPair)
                {
                    Position = (int)branchTargetAfterThisPair;
                    if (DelayBranchPending)
                    {
                        BranchPending = true;
                        BranchTarget = DelayBranchTarget;
                        DelayBranchPending = false;
                    }
                }

                if (ic.T_BIT && (v0registers->FBRST & 0x8u) != 0)
                {
                    System.Threading.Interlocked.Or(ref v0registers->VPU_STAT, 0x04u);
                    Intc.SetInterrupt(Intc.IRQ.VU0);
                    stopAfterThisPair = true;
                }

                if (ic.D_BIT && (v0registers->FBRST & 0x4u) != 0)
                {
                    System.Threading.Interlocked.Or(ref v0registers->VPU_STAT, 0x02u);
                    Intc.SetInterrupt(Intc.IRQ.VU0);
                    stopAfterThisPair = true;
                }

                if (stopAfterThisPair)
                {
                    FlushMicroPipelines();

                    Running = false;
                    System.Threading.Interlocked.And(ref v0registers->VPU_STAT, ~0x1u);

                    Vif.NotifyVuMicroStopped(0);

                    EBitPending = false;
                    TBitPending = false;
                    DBitPending = false;

                    if (BranchPending)
                        Position = (int)BranchTarget;
                    BranchPending = false;
                    BranchTarget = 0;
                    DelayBranchPending = false;
                    DelayBranchTarget = 0;
                    BranchDelaySlotActive = false;
                    BranchDelaySlotTarget = 0;

                    //ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"[VU0] Micro Program Finished");
                    break;
                }

                if (ic.E_BIT)
                    EBitPending = true;

                if (ic.T_BIT)
                    TBitPending = true;

                if (ic.D_BIT)
                    DBitPending = true;

                if (ic.M_BIT)
                {
                    v0registers->mBitBreak = 1;
                    break;
                }
            }

            runState->Count = unchecked(runState->Count + ran);
            runState->CyclesRan = ran;
            return ran;
        }

        public unsafe void Tick()
        {
            Run(1);
        }


        private const uint FmacDescValid = 0x00000200u;
        private const uint FmacDescBits = 0x000003FFu;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static uint PackFmacDescriptor(int reg, int mask)
        {
            reg &= 0x1F;
            mask &= 0xF;
            if (reg == 0 || mask == 0)
                return 0;
            return FmacDescValid | (uint)reg | ((uint)mask << 5);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static uint PackFmacStage(uint upperWrite, uint lowerWrite)
        {
            return (upperWrite & FmacDescBits) | ((lowerWrite & FmacDescBits) << 16);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private void AdvanceFmacPipeline(int cycles)
        {
            if (cycles <= 0)
                return;

            ref FmacPipe pipe = ref FmacPipeState;
            if (cycles >= 4)
            {
                pipe = default;
                return;
            }

            if (cycles == 3)
            {
                pipe.Stage3 = pipe.Stage0;
                pipe.Stage2 = 0;
                pipe.Stage1 = 0;
                pipe.Stage0 = 0;
                return;
            }

            if (cycles == 2)
            {
                pipe.Stage3 = pipe.Stage1;
                pipe.Stage2 = pipe.Stage0;
                pipe.Stage1 = 0;
                pipe.Stage0 = 0;
                return;
            }

            pipe.Stage3 = pipe.Stage2;
            pipe.Stage2 = pipe.Stage1;
            pipe.Stage1 = pipe.Stage0;
            pipe.Stage0 = 0;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private void IssueFmacStage(uint stage)
        {
            FmacPipeState.Stage0 = stage;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static bool FmacDescriptorHazard(uint producer, uint reader)
        {
            if ((producer & FmacDescValid) == 0 || (reader & FmacDescValid) == 0)
                return false;
            return (producer & 0x1Fu) == (reader & 0x1Fu) &&
                   (((producer >> 5) & 0xFu) & ((reader >> 5) & 0xFu)) != 0;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static bool FmacStageHazard(uint stage, uint reader)
        {
            return FmacDescriptorHazard(stage & FmacDescBits, reader) ||
                   FmacDescriptorHazard((stage >> 16) & FmacDescBits, reader);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private bool HasFmacReadHazard(ref VU_ICacheEntry ic)
        {
            // Stage3 has reached writeback age and is readable this cycle. Only the
            // previous three issue cycles can still block the register-read stage.
            ref FmacPipe pipe = ref FmacPipeState;
            uint r0 = ic.FmacRead0;
            uint r1 = ic.FmacRead1;
            uint r2 = ic.FmacRead2;
            uint r3 = ic.FmacRead3;

            return FmacStageHazard(pipe.Stage0, r0) || FmacStageHazard(pipe.Stage1, r0) || FmacStageHazard(pipe.Stage2, r0) ||
                   FmacStageHazard(pipe.Stage0, r1) || FmacStageHazard(pipe.Stage1, r1) || FmacStageHazard(pipe.Stage2, r1) ||
                   FmacStageHazard(pipe.Stage0, r2) || FmacStageHazard(pipe.Stage1, r2) || FmacStageHazard(pipe.Stage2, r2) ||
                   FmacStageHazard(pipe.Stage0, r3) || FmacStageHazard(pipe.Stage1, r3) || FmacStageHazard(pipe.Stage2, r3);
        }

        private static int FmacComponentMask(int field)
        {
            return 0x8 >> (field & 3);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal void BeginMacroPipeline(EE.EE cpu, ref R5900.ICacheEntry ic)
        {
            // A running microprogram owns the shared VU0 pipeline clock. The existing
            // per-handler SyncCycles / FinishProgram interlock resolves that side before
            // the macro body is allowed to observe or modify VU0 state.
            if (Running)
                return;

            SyncMacroPipelineToCount(cpu);

            BuildMacroFmacReads(ref ic, out uint read0, out uint read1);
            int stallCycles = GetFmacReadStallCycles(read0, read1);
            if (stallCycles != 0)
                AdvancePipeline(stallCycles);

            // FDIV has one hardware producer. A second DIV/SQRT/RSQRT, and VWAITQ,
            // hold the EE until the existing Q operation completes. Ordinary *q FMAC
            // instructions deliberately do NOT wait and therefore see the old Q.
            if (MacroWaitsForQProducer(ic.MacroIndex) && QBusyCycles > 0)
            {
                int qStall = QBusyCycles;
                AdvancePipeline(qStall);
                stallCycles += qStall;
            }

            if (stallCycles != 0)
            {
                cpu.CPr[9] = unchecked(cpu.CPr[9] + ((uint)stallCycles * EeCountPerVuCycle));
                MacroPipeCount = cpu.CPr[9];
                MacroPipeClockValid = 1;
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal int EndMacroPipeline(EE.EE cpu, ref R5900.ICacheEntry ic)
        {
            // A transfer permitted while micro VU0 remains active does not create a
            // separate macro clock. The active micro Run() path continues to own time.
            if (Running)
            {
                MacroPipeClockValid = 0;
                return 0;
            }

            // The macro instruction itself occupies one shared VU0/EE issue cycle.
            // Age every older in-flight operation first, then issue this instruction's
            // VF producer into Stage0, matching the micro Run() ordering.
            AdvancePipeline(1);
            IssueFmacStage(BuildMacroFmacWrite(ref ic));

            // The EE increments COUNT for the instruction after the handler returns.
            // Record the post-retirement COUNT now so the next macro touch measures only
            // EE instructions that elapsed after this one.
            MacroPipeCount = unchecked(cpu.CPr[9] + EeCountPerVuCycle);
            MacroPipeClockValid = 1;
            return 0;
        }

        internal void PrepareMacroToMicro(EE.EE cpu)
        {
            if (!Running)
                SyncMacroPipelineToCount(cpu);

            // VCALLMS/VCALLMSR itself consumes one shared VU0/EE cycle before micro
            // execution begins. Keep still-in-flight results intact for the micro side.
            AdvancePipeline(1);
            MacroPipeClockValid = 0;
        }

        private void SyncMacroPipelineToCount(EE.EE cpu)
        {
            uint now = cpu.CPr[9];
            if (MacroPipeClockValid == 0)
            {
                MacroPipeCount = now;
                MacroPipeClockValid = 1;
                return;
            }

            uint elapsedCount = unchecked(now - MacroPipeCount);
            uint elapsedCycles = elapsedCount / EeCountPerVuCycle;
            if (elapsedCycles == 0)
                return;

            // AdvancePipeline takes an int batch, but the clock domain remains unsigned.
            // A single macro synchronization can never legitimately need >2^31 cycles;
            // if it ever does, consume a bounded chunk and leave the remainder for the
            // next scheduler touch instead of reinterpreting bit 31 as a sign.
            int batch = elapsedCycles > int.MaxValue ? int.MaxValue : (int)elapsedCycles;
            AdvancePipeline(batch);
            MacroPipeCount = unchecked(MacroPipeCount + ((uint)batch * EeCountPerVuCycle));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private int GetFmacReadStallCycles(uint read0, uint read1)
        {
            ref FmacPipe pipe = ref FmacPipeState;
            if (FmacStageHazard(pipe.Stage0, read0) || FmacStageHazard(pipe.Stage0, read1))
                return 3;
            if (FmacStageHazard(pipe.Stage1, read0) || FmacStageHazard(pipe.Stage1, read1))
                return 2;
            if (FmacStageHazard(pipe.Stage2, read0) || FmacStageHazard(pipe.Stage2, read1))
                return 1;
            return 0;
        }

        private static bool MacroWaitsForQProducer(int op)
        {
            return op == MacroOp.ASM_MACRO_VDIV ||
                   op == MacroOp.ASM_MACRO_VSQRT ||
                   op == MacroOp.ASM_MACRO_VRSQRT ||
                   op == MacroOp.ASM_MACRO_VWAITQ;
        }

        private static bool MacroWritesAcc(int op)
        {
            return op == MacroOp.ASM_MACRO_VADDA ||
                   op == MacroOp.ASM_MACRO_VADDAi ||
                   op == MacroOp.ASM_MACRO_VADDAq ||
                   op == MacroOp.ASM_MACRO_VADDAw ||
                   op == MacroOp.ASM_MACRO_VADDAx ||
                   op == MacroOp.ASM_MACRO_VADDAy ||
                   op == MacroOp.ASM_MACRO_VADDAz ||
                   op == MacroOp.ASM_MACRO_VMADDA ||
                   op == MacroOp.ASM_MACRO_VMADDAi ||
                   op == MacroOp.ASM_MACRO_VMADDAq ||
                   op == MacroOp.ASM_MACRO_VMADDAw ||
                   op == MacroOp.ASM_MACRO_VMADDAx ||
                   op == MacroOp.ASM_MACRO_VMADDAy ||
                   op == MacroOp.ASM_MACRO_VMADDAz ||
                   op == MacroOp.ASM_MACRO_VMSUBA ||
                   op == MacroOp.ASM_MACRO_VMSUBAi ||
                   op == MacroOp.ASM_MACRO_VMSUBAq ||
                   op == MacroOp.ASM_MACRO_VMSUBAw ||
                   op == MacroOp.ASM_MACRO_VMSUBAx ||
                   op == MacroOp.ASM_MACRO_VMSUBAy ||
                   op == MacroOp.ASM_MACRO_VMSUBAz ||
                   op == MacroOp.ASM_MACRO_VMULA ||
                   op == MacroOp.ASM_MACRO_VMULAi ||
                   op == MacroOp.ASM_MACRO_VMULAq ||
                   op == MacroOp.ASM_MACRO_VMULAw ||
                   op == MacroOp.ASM_MACRO_VMULAx ||
                   op == MacroOp.ASM_MACRO_VMULAy ||
                   op == MacroOp.ASM_MACRO_VMULAz ||
                   op == MacroOp.ASM_MACRO_VSUBA ||
                   op == MacroOp.ASM_MACRO_VSUBAi ||
                   op == MacroOp.ASM_MACRO_VSUBAq ||
                   op == MacroOp.ASM_MACRO_VSUBAw ||
                   op == MacroOp.ASM_MACRO_VSUBAx ||
                   op == MacroOp.ASM_MACRO_VSUBAy ||
                   op == MacroOp.ASM_MACRO_VSUBAz ||
                   op == MacroOp.ASM_MACRO_VOPMULA;
        }

        private static bool MacroUsesIOrQScalar(int op)
        {
            return op == MacroOp.ASM_MACRO_VADDAi ||
                   op == MacroOp.ASM_MACRO_VADDAq ||
                   op == MacroOp.ASM_MACRO_VADDi ||
                   op == MacroOp.ASM_MACRO_VADDq ||
                   op == MacroOp.ASM_MACRO_VMADDAi ||
                   op == MacroOp.ASM_MACRO_VMADDAq ||
                   op == MacroOp.ASM_MACRO_VMADDi ||
                   op == MacroOp.ASM_MACRO_VMADDq ||
                   op == MacroOp.ASM_MACRO_VMAXi ||
                   op == MacroOp.ASM_MACRO_VMINIi ||
                   op == MacroOp.ASM_MACRO_VMSUBAi ||
                   op == MacroOp.ASM_MACRO_VMSUBAq ||
                   op == MacroOp.ASM_MACRO_VMSUBi ||
                   op == MacroOp.ASM_MACRO_VMSUBq ||
                   op == MacroOp.ASM_MACRO_VMULAi ||
                   op == MacroOp.ASM_MACRO_VMULAq ||
                   op == MacroOp.ASM_MACRO_VMULi ||
                   op == MacroOp.ASM_MACRO_VMULq ||
                   op == MacroOp.ASM_MACRO_VSUBAi ||
                   op == MacroOp.ASM_MACRO_VSUBAq ||
                   op == MacroOp.ASM_MACRO_VSUBi ||
                   op == MacroOp.ASM_MACRO_VSUBq;
        }

        private static int MacroBroadcastReadMask(int op)
        {
            if (op == MacroOp.ASM_MACRO_VADDAx ||
                op == MacroOp.ASM_MACRO_VADDx ||
                op == MacroOp.ASM_MACRO_VMADDAx ||
                op == MacroOp.ASM_MACRO_VMADDx ||
                op == MacroOp.ASM_MACRO_VMAXx ||
                op == MacroOp.ASM_MACRO_VMINIx ||
                op == MacroOp.ASM_MACRO_VMSUBAx ||
                op == MacroOp.ASM_MACRO_VMSUBx ||
                op == MacroOp.ASM_MACRO_VMULAx ||
                op == MacroOp.ASM_MACRO_VMULx ||
                op == MacroOp.ASM_MACRO_VSUBAx ||
                op == MacroOp.ASM_MACRO_VSUBx) return 0x8;
            if (op == MacroOp.ASM_MACRO_VADDAy ||
                op == MacroOp.ASM_MACRO_VADDy ||
                op == MacroOp.ASM_MACRO_VMADDAy ||
                op == MacroOp.ASM_MACRO_VMADDy ||
                op == MacroOp.ASM_MACRO_VMAXy ||
                op == MacroOp.ASM_MACRO_VMINIy ||
                op == MacroOp.ASM_MACRO_VMSUBAy ||
                op == MacroOp.ASM_MACRO_VMSUBy ||
                op == MacroOp.ASM_MACRO_VMULAy ||
                op == MacroOp.ASM_MACRO_VMULy ||
                op == MacroOp.ASM_MACRO_VSUBAy ||
                op == MacroOp.ASM_MACRO_VSUBy) return 0x4;
            if (op == MacroOp.ASM_MACRO_VADDAz ||
                op == MacroOp.ASM_MACRO_VADDz ||
                op == MacroOp.ASM_MACRO_VMADDAz ||
                op == MacroOp.ASM_MACRO_VMADDz ||
                op == MacroOp.ASM_MACRO_VMAXz ||
                op == MacroOp.ASM_MACRO_VMINIz ||
                op == MacroOp.ASM_MACRO_VMSUBAz ||
                op == MacroOp.ASM_MACRO_VMSUBz ||
                op == MacroOp.ASM_MACRO_VMULAz ||
                op == MacroOp.ASM_MACRO_VMULz ||
                op == MacroOp.ASM_MACRO_VSUBAz ||
                op == MacroOp.ASM_MACRO_VSUBz) return 0x2;
            if (op == MacroOp.ASM_MACRO_VADDAw ||
                op == MacroOp.ASM_MACRO_VADDw ||
                op == MacroOp.ASM_MACRO_VMADDAw ||
                op == MacroOp.ASM_MACRO_VMADDw ||
                op == MacroOp.ASM_MACRO_VMAXw ||
                op == MacroOp.ASM_MACRO_VMINIw ||
                op == MacroOp.ASM_MACRO_VMSUBAw ||
                op == MacroOp.ASM_MACRO_VMSUBw ||
                op == MacroOp.ASM_MACRO_VMULAw ||
                op == MacroOp.ASM_MACRO_VMULw ||
                op == MacroOp.ASM_MACRO_VSUBAw ||
                op == MacroOp.ASM_MACRO_VSUBw) return 0x1;
            return 0;
        }

        private static bool IsMacroGeneralFmac(int op)
        {
            switch (op)
            {
                case MacroOp.ASM_MACRO_VADD:
                case MacroOp.ASM_MACRO_VADDA:
                case MacroOp.ASM_MACRO_VADDAi:
                case MacroOp.ASM_MACRO_VADDAq:
                case MacroOp.ASM_MACRO_VADDAw:
                case MacroOp.ASM_MACRO_VADDAx:
                case MacroOp.ASM_MACRO_VADDAy:
                case MacroOp.ASM_MACRO_VADDAz:
                case MacroOp.ASM_MACRO_VADDi:
                case MacroOp.ASM_MACRO_VADDq:
                case MacroOp.ASM_MACRO_VADDw:
                case MacroOp.ASM_MACRO_VADDx:
                case MacroOp.ASM_MACRO_VADDy:
                case MacroOp.ASM_MACRO_VADDz:
                case MacroOp.ASM_MACRO_VMADD:
                case MacroOp.ASM_MACRO_VMADDA:
                case MacroOp.ASM_MACRO_VMADDAi:
                case MacroOp.ASM_MACRO_VMADDAq:
                case MacroOp.ASM_MACRO_VMADDAw:
                case MacroOp.ASM_MACRO_VMADDAx:
                case MacroOp.ASM_MACRO_VMADDAy:
                case MacroOp.ASM_MACRO_VMADDAz:
                case MacroOp.ASM_MACRO_VMADDi:
                case MacroOp.ASM_MACRO_VMADDq:
                case MacroOp.ASM_MACRO_VMADDw:
                case MacroOp.ASM_MACRO_VMADDx:
                case MacroOp.ASM_MACRO_VMADDy:
                case MacroOp.ASM_MACRO_VMADDz:
                case MacroOp.ASM_MACRO_VMAX:
                case MacroOp.ASM_MACRO_VMAXi:
                case MacroOp.ASM_MACRO_VMAXw:
                case MacroOp.ASM_MACRO_VMAXx:
                case MacroOp.ASM_MACRO_VMAXy:
                case MacroOp.ASM_MACRO_VMAXz:
                case MacroOp.ASM_MACRO_VMINI:
                case MacroOp.ASM_MACRO_VMINIi:
                case MacroOp.ASM_MACRO_VMINIw:
                case MacroOp.ASM_MACRO_VMINIx:
                case MacroOp.ASM_MACRO_VMINIy:
                case MacroOp.ASM_MACRO_VMINIz:
                case MacroOp.ASM_MACRO_VMSUB:
                case MacroOp.ASM_MACRO_VMSUBA:
                case MacroOp.ASM_MACRO_VMSUBAi:
                case MacroOp.ASM_MACRO_VMSUBAq:
                case MacroOp.ASM_MACRO_VMSUBAw:
                case MacroOp.ASM_MACRO_VMSUBAx:
                case MacroOp.ASM_MACRO_VMSUBAy:
                case MacroOp.ASM_MACRO_VMSUBAz:
                case MacroOp.ASM_MACRO_VMSUBi:
                case MacroOp.ASM_MACRO_VMSUBq:
                case MacroOp.ASM_MACRO_VMSUBw:
                case MacroOp.ASM_MACRO_VMSUBx:
                case MacroOp.ASM_MACRO_VMSUBy:
                case MacroOp.ASM_MACRO_VMSUBz:
                case MacroOp.ASM_MACRO_VMUL:
                case MacroOp.ASM_MACRO_VMULA:
                case MacroOp.ASM_MACRO_VMULAi:
                case MacroOp.ASM_MACRO_VMULAq:
                case MacroOp.ASM_MACRO_VMULAw:
                case MacroOp.ASM_MACRO_VMULAx:
                case MacroOp.ASM_MACRO_VMULAy:
                case MacroOp.ASM_MACRO_VMULAz:
                case MacroOp.ASM_MACRO_VMULi:
                case MacroOp.ASM_MACRO_VMULq:
                case MacroOp.ASM_MACRO_VMULw:
                case MacroOp.ASM_MACRO_VMULx:
                case MacroOp.ASM_MACRO_VMULy:
                case MacroOp.ASM_MACRO_VMULz:
                case MacroOp.ASM_MACRO_VSUB:
                case MacroOp.ASM_MACRO_VSUBA:
                case MacroOp.ASM_MACRO_VSUBAi:
                case MacroOp.ASM_MACRO_VSUBAq:
                case MacroOp.ASM_MACRO_VSUBAw:
                case MacroOp.ASM_MACRO_VSUBAx:
                case MacroOp.ASM_MACRO_VSUBAy:
                case MacroOp.ASM_MACRO_VSUBAz:
                case MacroOp.ASM_MACRO_VSUBi:
                case MacroOp.ASM_MACRO_VSUBq:
                case MacroOp.ASM_MACRO_VSUBw:
                case MacroOp.ASM_MACRO_VSUBx:
                case MacroOp.ASM_MACRO_VSUBy:
                case MacroOp.ASM_MACRO_VSUBz:
                    return true;
                default:
                    return false;
            }
        }

        private static void BuildMacroFmacReads(ref R5900.ICacheEntry ic, out uint read0, out uint read1)
        {
            read0 = 0;
            read1 = 0;
            int op = ic.MacroIndex;
            int dest = ic.MacroDest & 0xF;

            if (op == MacroOp.ASM_MACRO_VCLIP)
            {
                read0 = PackFmacDescriptor(ic.Fs, 0xE);
                read1 = PackFmacDescriptor(ic.Ft, 0x1);
                return;
            }

            if (op == MacroOp.ASM_MACRO_VDIV || op == MacroOp.ASM_MACRO_VRSQRT)
            {
                read0 = PackFmacDescriptor(ic.Fs, FmacComponentMask(ic.MacroFsf));
                read1 = PackFmacDescriptor(ic.Ft, FmacComponentMask(ic.MacroFtf));
                return;
            }

            if (op == MacroOp.ASM_MACRO_VSQRT)
            {
                read0 = PackFmacDescriptor(ic.Ft, FmacComponentMask(ic.MacroFtf));
                return;
            }

            if (op == MacroOp.ASM_MACRO_VABS ||
                op == MacroOp.ASM_MACRO_VFTOI0 || op == MacroOp.ASM_MACRO_VFTOI4 ||
                op == MacroOp.ASM_MACRO_VFTOI12 || op == MacroOp.ASM_MACRO_VFTOI15 ||
                op == MacroOp.ASM_MACRO_VITOF0 || op == MacroOp.ASM_MACRO_VITOF4 ||
                op == MacroOp.ASM_MACRO_VITOF12 || op == MacroOp.ASM_MACRO_VITOF15)
            {
                read0 = PackFmacDescriptor(ic.Fs, dest);
                return;
            }

            if (op == MacroOp.ASM_MACRO_VOPMULA || op == MacroOp.ASM_MACRO_VOPMSUB)
            {
                read0 = PackFmacDescriptor(ic.Fs, 0xE);
                read1 = PackFmacDescriptor(ic.Ft, 0xE);
                return;
            }

            if (op == MacroOp.ASM_MACRO_VMOVE)
            {
                read0 = PackFmacDescriptor(ic.Fs, dest);
                return;
            }

            if (op == MacroOp.ASM_MACRO_VMR32)
            {
                int mask = 0;
                if ((dest & 0x8) != 0) mask |= 0x4;
                if ((dest & 0x4) != 0) mask |= 0x2;
                if ((dest & 0x2) != 0) mask |= 0x1;
                if ((dest & 0x1) != 0) mask |= 0x8;
                read0 = PackFmacDescriptor(ic.Fs, mask);
                return;
            }

            if (op == MacroOp.ASM_MACRO_VMTIR)
            {
                read0 = PackFmacDescriptor(ic.Fs, FmacComponentMask(ic.MacroFsf));
                return;
            }

            if (op == MacroOp.ASM_MACRO_VSQD || op == MacroOp.ASM_MACRO_VSQI)
            {
                read0 = PackFmacDescriptor(ic.Fs, dest);
                return;
            }

            if (op == MacroOp.ASM_MACRO_VRINIT || op == MacroOp.ASM_MACRO_VRXOR)
            {
                read0 = PackFmacDescriptor(ic.Fs, FmacComponentMask(ic.MacroFsf));
                return;
            }

            // EE-side VF reads must observe the same FMAC interlock.
            if (op == MacroOp.ASM_MACRO_QMFC2)
            {
                read0 = PackFmacDescriptor(ic.Rd, 0xF);
                return;
            }

            if (op == MacroOp.ASM_MACRO_SQC2)
            {
                read0 = PackFmacDescriptor(ic.Ft, 0xF);
                return;
            }

            if (!IsMacroGeneralFmac(op) || dest == 0)
                return;

            read0 = PackFmacDescriptor(ic.Fs, dest);
            int broadcast = MacroBroadcastReadMask(op);
            if (broadcast != 0)
                read1 = PackFmacDescriptor(ic.Ft, broadcast);
            else if (!MacroUsesIOrQScalar(op))
                read1 = PackFmacDescriptor(ic.Ft, dest);
        }

        private static uint BuildMacroFmacWrite(ref R5900.ICacheEntry ic)
        {
            int op = ic.MacroIndex;

            // OPMULA/OPMSUB use the fixed xyz vector field; MacroDest is not the
            // architectural destination mask for OPMSUB. Keep this before the generic
            // zero-mask rejection so its VF destination still enters the FMAC pipe.
            if (op == MacroOp.ASM_MACRO_VOPMSUB)
                return PackFmacDescriptor(ic.Fd, 0xE);

            int dest = ic.MacroDest & 0xF;
            if (dest == 0)
                return 0;

            if (op == MacroOp.ASM_MACRO_VABS ||
                op == MacroOp.ASM_MACRO_VFTOI0 || op == MacroOp.ASM_MACRO_VFTOI4 ||
                op == MacroOp.ASM_MACRO_VFTOI12 || op == MacroOp.ASM_MACRO_VFTOI15 ||
                op == MacroOp.ASM_MACRO_VITOF0 || op == MacroOp.ASM_MACRO_VITOF4 ||
                op == MacroOp.ASM_MACRO_VITOF12 || op == MacroOp.ASM_MACRO_VITOF15 ||
                op == MacroOp.ASM_MACRO_VMOVE ||
                op == MacroOp.ASM_MACRO_VMR32 ||
                op == MacroOp.ASM_MACRO_VMFIR ||
                op == MacroOp.ASM_MACRO_VLQD || op == MacroOp.ASM_MACRO_VLQI ||
                op == MacroOp.ASM_MACRO_VRGET || op == MacroOp.ASM_MACRO_VRNEXT)
                return PackFmacDescriptor(ic.Ft, dest);

            if (!IsMacroGeneralFmac(op) || MacroWritesAcc(op))
                return 0;

            return PackFmacDescriptor(ic.Fd, dest);
        }

        private static void AddFmacRead(ref VU_ICacheEntry ic, int reg, int mask)
        {
            uint d = PackFmacDescriptor(reg, mask);
            if (d == 0)
                return;

            int r = reg & 0x1F;
            uint mergedMask = (uint)(mask & 0xF);
            if ((ic.FmacRead0 & FmacDescValid) != 0 && (ic.FmacRead0 & 0x1F) == r)
            {
                ic.FmacRead0 |= mergedMask << 5;
                return;
            }
            if ((ic.FmacRead1 & FmacDescValid) != 0 && (ic.FmacRead1 & 0x1F) == r)
            {
                ic.FmacRead1 |= mergedMask << 5;
                return;
            }
            if ((ic.FmacRead2 & FmacDescValid) != 0 && (ic.FmacRead2 & 0x1F) == r)
            {
                ic.FmacRead2 |= mergedMask << 5;
                return;
            }
            if ((ic.FmacRead3 & FmacDescValid) != 0 && (ic.FmacRead3 & 0x1F) == r)
            {
                ic.FmacRead3 |= mergedMask << 5;
                return;
            }

            if (ic.FmacRead0 == 0) ic.FmacRead0 = d;
            else if (ic.FmacRead1 == 0) ic.FmacRead1 = d;
            else if (ic.FmacRead2 == 0) ic.FmacRead2 = d;
            else if (ic.FmacRead3 == 0) ic.FmacRead3 = d;
        }

        private static void BuildFmacMetadata(ref VU_ICacheEntry ic)
        {
            ic.FmacRead0 = 0;
            ic.FmacRead1 = 0;
            ic.FmacRead2 = 0;
            ic.FmacRead3 = 0;
            ic.FmacUpperWrite = 0;
            ic.FmacLowerWrite = 0;

            BuildUpperFmacReads(ref ic);
            if (!ic.I_BIT)
                BuildLowerFmacReads(ref ic);

            int upperWrite = UpperVectorWrite(ic.UpperIndex, ref ic);
            if (upperWrite != 0)
            {
                int upperWriteMask = ic.UpperIndex == UpperOp.ASM_UPPER_OPMSUB ? 0xE : ic.U_DEST;
                ic.FmacUpperWrite = PackFmacDescriptor(upperWrite, upperWriteMask);
            }

            if (!ic.I_BIT)
            {
                int lowerWrite = LowerVectorWrite(ic.LowerIndex, ref ic);
                if (lowerWrite != 0)
                    ic.FmacLowerWrite = PackFmacDescriptor(lowerWrite, ic.L_DEST);
            }
        }

        private static void BuildUpperFmacReads(ref VU_ICacheEntry ic)
        {
            int op = ic.UpperIndex;
            if (op < 0 || op == UpperOp.ASM_UPPER_NOP)
                return;

            if (op == UpperOp.ASM_UPPER_CLIP)
            {
                AddFmacRead(ref ic, ic.U_FS, 0xE);
                AddFmacRead(ref ic, ic.U_FT, 0x1);
                return;
            }

            if (op == UpperOp.ASM_UPPER_ABS ||
                op == UpperOp.ASM_UPPER_FTOI0 || op == UpperOp.ASM_UPPER_FTOI4 ||
                op == UpperOp.ASM_UPPER_FTOI12 || op == UpperOp.ASM_UPPER_FTOI15 ||
                op == UpperOp.ASM_UPPER_ITOF0 || op == UpperOp.ASM_UPPER_ITOF4 ||
                op == UpperOp.ASM_UPPER_ITOF12 || op == UpperOp.ASM_UPPER_ITOF15)
            {
                AddFmacRead(ref ic, ic.U_FS, ic.U_DEST);
                return;
            }

            if (op == UpperOp.ASM_UPPER_OPMULA || op == UpperOp.ASM_UPPER_OPMSUB)
            {
                AddFmacRead(ref ic, ic.U_FS, 0xE);
                AddFmacRead(ref ic, ic.U_FT, 0xE);
                return;
            }

            if (ic.U_DEST == 0)
                return;

            AddFmacRead(ref ic, ic.U_FS, ic.U_DEST);

            int broadcastMask = UpperBroadcastReadMask(op);
            if (broadcastMask != 0)
            {
                AddFmacRead(ref ic, ic.U_FT, broadcastMask);
                return;
            }

            if (!UpperUsesIOrQScalar(op))
                AddFmacRead(ref ic, ic.U_FT, ic.U_DEST);
        }

        private static bool UpperUsesIOrQScalar(int op)
        {
            return op == UpperOp.ASM_UPPER_ADDi || op == UpperOp.ASM_UPPER_ADDq ||
                   op == UpperOp.ASM_UPPER_ADDAi || op == UpperOp.ASM_UPPER_ADDAq ||
                   op == UpperOp.ASM_UPPER_MADDi || op == UpperOp.ASM_UPPER_MADDq ||
                   op == UpperOp.ASM_UPPER_MADDAi || op == UpperOp.ASM_UPPER_MADDAq ||
                   op == UpperOp.ASM_UPPER_MAXi ||
                   op == UpperOp.ASM_UPPER_MINIi ||
                   op == UpperOp.ASM_UPPER_MSUBi || op == UpperOp.ASM_UPPER_MSUBq ||
                   op == UpperOp.ASM_UPPER_MSUBAi || op == UpperOp.ASM_UPPER_MSUBAq ||
                   op == UpperOp.ASM_UPPER_MULi || op == UpperOp.ASM_UPPER_MULq ||
                   op == UpperOp.ASM_UPPER_MULAi || op == UpperOp.ASM_UPPER_MULAq ||
                   op == UpperOp.ASM_UPPER_SUBi || op == UpperOp.ASM_UPPER_SUBq ||
                   op == UpperOp.ASM_UPPER_SUBAi || op == UpperOp.ASM_UPPER_SUBAq;
        }

        private static int UpperBroadcastReadMask(int op)
        {
            if (op == UpperOp.ASM_UPPER_ADDx || op == UpperOp.ASM_UPPER_ADDAx ||
                op == UpperOp.ASM_UPPER_MADDx || op == UpperOp.ASM_UPPER_MADDAx ||
                op == UpperOp.ASM_UPPER_MAXx || op == UpperOp.ASM_UPPER_MINIx ||
                op == UpperOp.ASM_UPPER_MSUBx || op == UpperOp.ASM_UPPER_MSUBAx ||
                op == UpperOp.ASM_UPPER_MULx || op == UpperOp.ASM_UPPER_MULAx ||
                op == UpperOp.ASM_UPPER_SUBx || op == UpperOp.ASM_UPPER_SUBAx)
                return 0x8;

            if (op == UpperOp.ASM_UPPER_ADDy || op == UpperOp.ASM_UPPER_ADDAy ||
                op == UpperOp.ASM_UPPER_MADDy || op == UpperOp.ASM_UPPER_MADDAy ||
                op == UpperOp.ASM_UPPER_MAXy || op == UpperOp.ASM_UPPER_MINIy ||
                op == UpperOp.ASM_UPPER_MSUBy || op == UpperOp.ASM_UPPER_MSUBAy ||
                op == UpperOp.ASM_UPPER_MULy || op == UpperOp.ASM_UPPER_MULAy ||
                op == UpperOp.ASM_UPPER_SUBy || op == UpperOp.ASM_UPPER_SUBAy)
                return 0x4;

            if (op == UpperOp.ASM_UPPER_ADDz || op == UpperOp.ASM_UPPER_ADDAz ||
                op == UpperOp.ASM_UPPER_MADDz || op == UpperOp.ASM_UPPER_MADDAz ||
                op == UpperOp.ASM_UPPER_MAXz || op == UpperOp.ASM_UPPER_MINIz ||
                op == UpperOp.ASM_UPPER_MSUBz || op == UpperOp.ASM_UPPER_MSUBAz ||
                op == UpperOp.ASM_UPPER_MULz || op == UpperOp.ASM_UPPER_MULAz ||
                op == UpperOp.ASM_UPPER_SUBz || op == UpperOp.ASM_UPPER_SUBAz)
                return 0x2;

            if (op == UpperOp.ASM_UPPER_ADDw || op == UpperOp.ASM_UPPER_ADDAw ||
                op == UpperOp.ASM_UPPER_MADDw || op == UpperOp.ASM_UPPER_MADDAw ||
                op == UpperOp.ASM_UPPER_MAXw || op == UpperOp.ASM_UPPER_MINIw ||
                op == UpperOp.ASM_UPPER_MSUBw || op == UpperOp.ASM_UPPER_MSUBAw ||
                op == UpperOp.ASM_UPPER_MULw || op == UpperOp.ASM_UPPER_MULAw ||
                op == UpperOp.ASM_UPPER_SUBw || op == UpperOp.ASM_UPPER_SUBAw)
                return 0x1;

            return 0;
        }

        private static void BuildLowerFmacReads(ref VU_ICacheEntry ic)
        {
            int op = ic.LowerIndex;
            int component = FmacComponentMask(ic.L_FSF);
            int ftComponent = FmacComponentMask(ic.L_FTF);

            if (op == LowerOp.ASM_LOWER_DIV || op == LowerOp.ASM_LOWER_RSQRT)
            {
                AddFmacRead(ref ic, ic.L_FS, component);
                AddFmacRead(ref ic, ic.L_FT, ftComponent);
                return;
            }

            if (op == LowerOp.ASM_LOWER_SQRT)
            {
                AddFmacRead(ref ic, ic.L_FT, ftComponent);
                return;
            }

            if (op == LowerOp.ASM_LOWER_EATAN || op == LowerOp.ASM_LOWER_EEXP ||
                op == LowerOp.ASM_LOWER_ERCPR || op == LowerOp.ASM_LOWER_ERSQRT ||
                op == LowerOp.ASM_LOWER_ESIN || op == LowerOp.ASM_LOWER_ESQRT ||
                op == LowerOp.ASM_LOWER_MTIR || op == LowerOp.ASM_LOWER_RINIT ||
                op == LowerOp.ASM_LOWER_RXOR)
            {
                AddFmacRead(ref ic, ic.L_FS, component);
                return;
            }

            if (op == LowerOp.ASM_LOWER_EATANxy)
            {
                AddFmacRead(ref ic, ic.L_FS, 0xC);
                return;
            }

            if (op == LowerOp.ASM_LOWER_EATANxz)
            {
                AddFmacRead(ref ic, ic.L_FS, 0xA);
                return;
            }

            if (op == LowerOp.ASM_LOWER_ELENG || op == LowerOp.ASM_LOWER_ERLENG ||
                op == LowerOp.ASM_LOWER_ERSADD || op == LowerOp.ASM_LOWER_ESADD)
            {
                AddFmacRead(ref ic, ic.L_FS, 0xE);
                return;
            }

            if (op == LowerOp.ASM_LOWER_ESUM)
            {
                AddFmacRead(ref ic, ic.L_FS, 0xF);
                return;
            }

            if (op == LowerOp.ASM_LOWER_MOVE ||
                op == LowerOp.ASM_LOWER_SQ || op == LowerOp.ASM_LOWER_SQD || op == LowerOp.ASM_LOWER_SQI)
            {
                AddFmacRead(ref ic, ic.L_FS, ic.L_DEST);
                return;
            }

            if (op == LowerOp.ASM_LOWER_MR32)
            {
                int mask = 0;
                if ((ic.L_DEST & 0x8) != 0) mask |= 0x4; // x <- y
                if ((ic.L_DEST & 0x4) != 0) mask |= 0x2; // y <- z
                if ((ic.L_DEST & 0x2) != 0) mask |= 0x1; // z <- w
                if ((ic.L_DEST & 0x1) != 0) mask |= 0x8; // w <- x
                AddFmacRead(ref ic, ic.L_FS, mask);
            }
        }

        private static bool LowerReadsFlags(int lowerIndex)
        {
            return lowerIndex == LowerOp.ASM_LOWER_FCAND ||
                   lowerIndex == LowerOp.ASM_LOWER_FCEQ ||
                   lowerIndex == LowerOp.ASM_LOWER_FCGET ||
                   lowerIndex == LowerOp.ASM_LOWER_FCOR ||
                   lowerIndex == LowerOp.ASM_LOWER_FMAND ||
                   lowerIndex == LowerOp.ASM_LOWER_FMEQ ||
                   lowerIndex == LowerOp.ASM_LOWER_FMOR ||
                   lowerIndex == LowerOp.ASM_LOWER_FSAND ||
                   lowerIndex == LowerOp.ASM_LOWER_FSEQ ||
                   lowerIndex == LowerOp.ASM_LOWER_FSOR;
        }

        internal static bool LowerReadsClip(int lowerIndex)
        {
            return lowerIndex == LowerOp.ASM_LOWER_FCAND ||
                   lowerIndex == LowerOp.ASM_LOWER_FCEQ ||
                   lowerIndex == LowerOp.ASM_LOWER_FCGET ||
                   lowerIndex == LowerOp.ASM_LOWER_FCOR;
        }

        internal static bool LowerWritesClip(int lowerIndex)
        {
            return lowerIndex == LowerOp.ASM_LOWER_FCSET;
        }

        internal static bool LowerHasNonVectorSideEffect(int lowerIndex)
        {
            // When the upper and lower op write the same VF register the lower's VF write is
            // dropped, but its other effects survive: microVU mVUsetCycles keeps the op (noWriteVF)
            // when it modifies R or a VI and only NOPs it otherwise. These bodies already gate
            // their VF write on SuppressLowerVectorWrite and still run the VI/R update.
            return lowerIndex == LowerOp.ASM_LOWER_LQD ||
                   lowerIndex == LowerOp.ASM_LOWER_LQI ||
                   lowerIndex == LowerOp.ASM_LOWER_RNEXT;
        }

        internal static int UpperVectorWrite(int upperIndex, ref VU_ICacheEntry ic)
        {
            if (upperIndex < 0 ||
                upperIndex == UpperOp.ASM_UPPER_NOP ||
                upperIndex == UpperOp.ASM_UPPER_CLIP ||
                WritesAcc(upperIndex))
                return 0;

            return UpperVectorTarget(upperIndex, ref ic) & 0x1F;
        }

        internal static int LowerVectorWrite(int lowerIndex, ref VU_ICacheEntry ic)
        {
            return lowerIndex switch
            {
                LowerOp.ASM_LOWER_LQ or
                LowerOp.ASM_LOWER_LQD or
                LowerOp.ASM_LOWER_LQI or
                LowerOp.ASM_LOWER_MFIR or
                LowerOp.ASM_LOWER_MFP or
                LowerOp.ASM_LOWER_MOVE or
                LowerOp.ASM_LOWER_MR32 or
                LowerOp.ASM_LOWER_RGET or
                LowerOp.ASM_LOWER_RNEXT => ic.L_FT & 0x1F,
                _ => 0,
            };
        }

        internal static int LowerVectorRead0(int lowerIndex, ref VU_ICacheEntry ic)
        {
            return lowerIndex switch
            {
                LowerOp.ASM_LOWER_DIV or
                LowerOp.ASM_LOWER_EATAN or
                LowerOp.ASM_LOWER_EATANxy or
                LowerOp.ASM_LOWER_EATANxz or
                LowerOp.ASM_LOWER_EEXP or
                LowerOp.ASM_LOWER_ELENG or
                LowerOp.ASM_LOWER_ERCPR or
                LowerOp.ASM_LOWER_ERLENG or
                LowerOp.ASM_LOWER_ERSADD or
                LowerOp.ASM_LOWER_ERSQRT or
                LowerOp.ASM_LOWER_ESADD or
                LowerOp.ASM_LOWER_ESIN or
                LowerOp.ASM_LOWER_ESQRT or
                LowerOp.ASM_LOWER_ESUM or
                LowerOp.ASM_LOWER_MOVE or
                LowerOp.ASM_LOWER_MR32 or
                LowerOp.ASM_LOWER_MTIR or
                LowerOp.ASM_LOWER_RINIT or
                LowerOp.ASM_LOWER_RSQRT or
                LowerOp.ASM_LOWER_RXOR or
                LowerOp.ASM_LOWER_SQ or
                LowerOp.ASM_LOWER_SQD or
                LowerOp.ASM_LOWER_SQI => ic.L_FS & 0x1F,
                LowerOp.ASM_LOWER_SQRT => ic.L_FT & 0x1F,
                _ => 0,
            };
        }

        internal static int LowerVectorRead1(int lowerIndex, ref VU_ICacheEntry ic)
        {
            return lowerIndex switch
            {
                LowerOp.ASM_LOWER_DIV or
                LowerOp.ASM_LOWER_RSQRT => ic.L_FT & 0x1F,
                _ => 0,
            };
        }

        internal static bool LowerWritesQ(int lowerIndex)
        {
            return lowerIndex == LowerOp.ASM_LOWER_DIV ||
                   lowerIndex == LowerOp.ASM_LOWER_SQRT ||
                   lowerIndex == LowerOp.ASM_LOWER_RSQRT;
        }

        internal static bool LowerWritesP(int lowerIndex)
        {
            return lowerIndex == LowerOp.ASM_LOWER_EATAN ||
                   lowerIndex == LowerOp.ASM_LOWER_EATANxy ||
                   lowerIndex == LowerOp.ASM_LOWER_EATANxz ||
                   lowerIndex == LowerOp.ASM_LOWER_EEXP ||
                   lowerIndex == LowerOp.ASM_LOWER_ELENG ||
                   lowerIndex == LowerOp.ASM_LOWER_ERCPR ||
                   lowerIndex == LowerOp.ASM_LOWER_ERLENG ||
                   lowerIndex == LowerOp.ASM_LOWER_ERSADD ||
                   lowerIndex == LowerOp.ASM_LOWER_ERSQRT ||
                   lowerIndex == LowerOp.ASM_LOWER_ESADD ||
                   lowerIndex == LowerOp.ASM_LOWER_ESIN ||
                   lowerIndex == LowerOp.ASM_LOWER_ESQRT ||
                   lowerIndex == LowerOp.ASM_LOWER_ESUM;
        }

        private static bool UpperWritesMacFlags(int upperIndex)
        {
            return WritesAcc(upperIndex) ||
                   upperIndex == UpperOp.ASM_UPPER_ADD ||
                   upperIndex == UpperOp.ASM_UPPER_ADDi ||
                   upperIndex == UpperOp.ASM_UPPER_ADDq ||
                   upperIndex == UpperOp.ASM_UPPER_ADDw ||
                   upperIndex == UpperOp.ASM_UPPER_ADDx ||
                   upperIndex == UpperOp.ASM_UPPER_ADDy ||
                   upperIndex == UpperOp.ASM_UPPER_ADDz ||
                   upperIndex == UpperOp.ASM_UPPER_MADD ||
                   upperIndex == UpperOp.ASM_UPPER_MADDi ||
                   upperIndex == UpperOp.ASM_UPPER_MADDq ||
                   upperIndex == UpperOp.ASM_UPPER_MADDw ||
                   upperIndex == UpperOp.ASM_UPPER_MADDx ||
                   upperIndex == UpperOp.ASM_UPPER_MADDy ||
                   upperIndex == UpperOp.ASM_UPPER_MADDz ||
                   upperIndex == UpperOp.ASM_UPPER_MSUB ||
                   upperIndex == UpperOp.ASM_UPPER_MSUBi ||
                   upperIndex == UpperOp.ASM_UPPER_MSUBq ||
                   upperIndex == UpperOp.ASM_UPPER_MSUBw ||
                   upperIndex == UpperOp.ASM_UPPER_MSUBx ||
                   upperIndex == UpperOp.ASM_UPPER_MSUBy ||
                   upperIndex == UpperOp.ASM_UPPER_MSUBz ||
                   upperIndex == UpperOp.ASM_UPPER_MUL ||
                   upperIndex == UpperOp.ASM_UPPER_MULi ||
                   upperIndex == UpperOp.ASM_UPPER_MULq ||
                   upperIndex == UpperOp.ASM_UPPER_MULw ||
                   upperIndex == UpperOp.ASM_UPPER_MULx ||
                   upperIndex == UpperOp.ASM_UPPER_MULy ||
                   upperIndex == UpperOp.ASM_UPPER_MULz ||
                   upperIndex == UpperOp.ASM_UPPER_OPMSUB ||
                   upperIndex == UpperOp.ASM_UPPER_SUB ||
                   upperIndex == UpperOp.ASM_UPPER_SUBi ||
                   upperIndex == UpperOp.ASM_UPPER_SUBq ||
                   upperIndex == UpperOp.ASM_UPPER_SUBw ||
                   upperIndex == UpperOp.ASM_UPPER_SUBx ||
                   upperIndex == UpperOp.ASM_UPPER_SUBy ||
                   upperIndex == UpperOp.ASM_UPPER_SUBz;
        }

        private static bool WritesAcc(int upperIndex)
        {
            return upperIndex == UpperOp.ASM_UPPER_ADDA ||
                   upperIndex == UpperOp.ASM_UPPER_ADDAi ||
                   upperIndex == UpperOp.ASM_UPPER_ADDAq ||
                   upperIndex == UpperOp.ASM_UPPER_ADDAw ||
                   upperIndex == UpperOp.ASM_UPPER_ADDAx ||
                   upperIndex == UpperOp.ASM_UPPER_ADDAy ||
                   upperIndex == UpperOp.ASM_UPPER_ADDAz ||
                   upperIndex == UpperOp.ASM_UPPER_MADDA ||
                   upperIndex == UpperOp.ASM_UPPER_MADDAi ||
                   upperIndex == UpperOp.ASM_UPPER_MADDAq ||
                   upperIndex == UpperOp.ASM_UPPER_MADDAw ||
                   upperIndex == UpperOp.ASM_UPPER_MADDAx ||
                   upperIndex == UpperOp.ASM_UPPER_MADDAy ||
                   upperIndex == UpperOp.ASM_UPPER_MADDAz ||
                   upperIndex == UpperOp.ASM_UPPER_MSUBA ||
                   upperIndex == UpperOp.ASM_UPPER_MSUBAi ||
                   upperIndex == UpperOp.ASM_UPPER_MSUBAq ||
                   upperIndex == UpperOp.ASM_UPPER_MSUBAw ||
                   upperIndex == UpperOp.ASM_UPPER_MSUBAx ||
                   upperIndex == UpperOp.ASM_UPPER_MSUBAy ||
                   upperIndex == UpperOp.ASM_UPPER_MSUBAz ||
                   upperIndex == UpperOp.ASM_UPPER_MULA ||
                   upperIndex == UpperOp.ASM_UPPER_MULAi ||
                   upperIndex == UpperOp.ASM_UPPER_MULAq ||
                   upperIndex == UpperOp.ASM_UPPER_MULAw ||
                   upperIndex == UpperOp.ASM_UPPER_MULAx ||
                   upperIndex == UpperOp.ASM_UPPER_MULAy ||
                   upperIndex == UpperOp.ASM_UPPER_MULAz ||
                   upperIndex == UpperOp.ASM_UPPER_SUBA ||
                   upperIndex == UpperOp.ASM_UPPER_SUBAi ||
                   upperIndex == UpperOp.ASM_UPPER_SUBAq ||
                   upperIndex == UpperOp.ASM_UPPER_SUBAw ||
                   upperIndex == UpperOp.ASM_UPPER_SUBAx ||
                   upperIndex == UpperOp.ASM_UPPER_SUBAy ||
                   upperIndex == UpperOp.ASM_UPPER_SUBAz ||
                   upperIndex == UpperOp.ASM_UPPER_OPMULA;
        }

        private static bool IsArithmeticUpper(int upperIndex)
        {
            return upperIndex != UpperOp.ASM_UPPER_ABS &&
                   upperIndex != UpperOp.ASM_UPPER_FTOI0 &&
                   upperIndex != UpperOp.ASM_UPPER_FTOI4 &&
                   upperIndex != UpperOp.ASM_UPPER_FTOI12 &&
                   upperIndex != UpperOp.ASM_UPPER_FTOI15;
        }

        internal static int UpperVectorTarget(int upperIndex, ref VU_ICacheEntry ic)
        {
            return upperIndex switch
            {
                UpperOp.ASM_UPPER_ABS or
                UpperOp.ASM_UPPER_FTOI0 or
                UpperOp.ASM_UPPER_FTOI12 or
                UpperOp.ASM_UPPER_FTOI15 or
                UpperOp.ASM_UPPER_FTOI4 or
                UpperOp.ASM_UPPER_ITOF0 or
                UpperOp.ASM_UPPER_ITOF12 or
                UpperOp.ASM_UPPER_ITOF15 or
                UpperOp.ASM_UPPER_ITOF4 => ic.U_FT,

                _ => ic.U_FD,
            };
        }

    }
}
