using PX86;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.HWController
{
    // ======================================================================================
    //  Each VIF unit's register stores and loads, as native code: the EE store and load
    //  paths' VIF classes land here, the unit by address bit 0x400.
    //
    //  void VifStore(uint reg, uint value)     ECX the register offset in the unit (0..0x1FF),
    //                                          EDX the (merged) word
    //
    //  FBRST and STAT run here: RST's reset (the registers it keeps, the M3P release, the
    //  DMA resume it schedules), FBK's force break, STP, STC's acknowledge with the resume
    //  of the retained input (ResumeDeferredInput, emitted with CheckQueue) and the DMA
    //  resumes it owes; STAT's FIFO direction, whose read side asks the GS for its download
    //  backlog (VIF1's; VIF0's STAT takes nothing). Every other register is the unit's
    //  emitted write routine. With VU1 on its thread (VIF1's VU-running test reads the
    //  worker), VIF1's managed switch runs.
    // ======================================================================================
    internal static unsafe partial class VIFx86
    {
        // [unit]: the store and the load (uint VifLoad(uint reg), an EE load of the unit's register).
        internal static readonly long* VifStoreCells = (long*)NativeMemory.AllocZeroed(16);
        internal static readonly long* VifLoadCells = (long*)NativeMemory.AllocZeroed(16);
        private static readonly nint[] unitWrite = new nint[2];
        private static readonly nint[] unitRead = new nint[2];

        // Eight pushes + the return address + the frame keep RSP 16-aligned.
        private const int StoreFrame = 0x98;
        private const int S_Value = 0x30, S_Saved = 0x40;                    // 20 saved words

        private static void BuildVifStore(VifRuntimeState* state, int id)
        {
            X64Emitter x = new X64Emitter();
            long stateBase = (long)state;
            long commit = unitCommit[id];
            long sched = (long)Vif.SchedulerNative;
            long vu1Run = id == 0 ? (long)VuSyncContext.Vu0Run                // the unit's VU
                : VuSyncContext.Available ? (long)VuSyncContext.Vu1Run : 0;
            void Commit() { x.MovReg64Imm64(RAX, commit); x.CallReg(RAX); }
            void Resume(X64Reg channel)
            {
                if (channel != RCX) x.MovReg32Reg32(RCX, channel);
                x.MovReg64Imm64(RAX, DmacNative.ResumeEntry);
                x.CallReg(RAX);
            }
            var done = new List<int>();
            var managed = new List<int>();

            x.Vzeroupper();
            x.Push(RBX); x.Push(RBP); x.Push(RSI); x.Push(RDI);
            x.Push(R12); x.Push(R13); x.Push(R14); x.Push(R15);
            x.Add64Imm(X64Reg.RSP, -StoreFrame);
            x.MovReg64Reg64(RBP, X64Reg.RSP);
            x.MovReg64Imm64(RBX, stateBase);
            x.And32Imm(RCX, 0x1FF);
            x.MovMem32(RBP, S_Value, RDX);
            x.Cmp32Imm(RCX, REG_FBRST);
            int fbrst = x.JeRel32Placeholder();
            x.Cmp32Imm(RCX, REG_STAT);
            int stat = x.JeRel32Placeholder();
            // Every other register: the unit's write routine lands it and commits.
            x.MovReg64Imm64(RAX, unitWrite[id]);
            x.CallReg(RAX);
            done.Add(x.JmpRel32Placeholder());

            // ---- FBRST ----
            x.PatchRel32(fbrst, x.Position);
            x.MovReg64Imm64(R13, sched);
            if (id == 1)
            {
                x.CmpMem32Imm8(R13, 12, 0);                                  // VU1 on its thread
                managed.Add(x.JnzRel32Placeholder());
            }
            x.Test32Imm(RDX, 1);
            int notRst = x.JzRel32Placeholder();
            {
                // RST: Reset(), keeping CYCLE..TOP, MARK, ROW and COL.
                int[] kept =
                {
                    St.Cycle, St.Mode, St.Num, St.Mask, St.Code, St.Itops, St.BaseReg, St.Ofst,
                    St.Tops, St.Itop, St.Top, St.Mark,
                    St.Row, St.Row + 4, St.Row + 8, St.Row + 12,
                    St.Col, St.Col + 4, St.Col + 8, St.Col + 12,
                };
                for (int i = 0; i < kept.Length; i++)
                {
                    x.Mov32(RAX, RBX, kept[i]);
                    x.MovMem32(RBP, S_Saved + i * 4, RAX);
                }
                string[] zero32 =
                {
                    nameof(VifRuntimeState.Stat), nameof(VifRuntimeState.Err), nameof(VifRuntimeState.StatErr0),
                    nameof(VifRuntimeState.StatErr1), nameof(VifRuntimeState.Fqc), nameof(VifRuntimeState.FifoPartialWords),
                    nameof(VifRuntimeState.StalledStop), nameof(VifRuntimeState.StalledForceBreak),
                    nameof(VifRuntimeState.StalledInterrupt), nameof(VifRuntimeState.InterruptDetected),
                    nameof(VifRuntimeState.InterruptLatchedThisInput), nameof(VifRuntimeState.MarkDetected),
                    nameof(VifRuntimeState.DoubleBufferFlag), nameof(VifRuntimeState.FifoDirectionRead),
                    nameof(VifRuntimeState.VuExecuting), nameof(VifRuntimeState.GifWait), nameof(VifRuntimeState.Vps),
                    nameof(VifRuntimeState.PendingCommandWords), nameof(VifRuntimeState.PendingCommand),
                    nameof(VifRuntimeState.PendingCommandCode), nameof(VifRuntimeState.PendingImmediate),
                    nameof(VifRuntimeState.PendingNum), nameof(VifRuntimeState.PayloadIndex),
                    nameof(VifRuntimeState.PendingDirectQwc), nameof(VifRuntimeState.PendingDirect),
                    nameof(VifRuntimeState.PendingDirectHl), nameof(VifRuntimeState.DirectGifWait),
                    nameof(VifRuntimeState.PendingInterruptStall), nameof(VifRuntimeState.DirectWordCount),
                    nameof(VifRuntimeState.QueuedVuHead), nameof(VifRuntimeState.QueuedVuTail),
                    nameof(VifRuntimeState.QueuedVuCount), nameof(VifRuntimeState.DeferredInputRead),
                    nameof(VifRuntimeState.DeferredInputCount), nameof(VifRuntimeState.DeferredWaitForVu),
                    nameof(VifRuntimeState.DeferredResumeScheduled), nameof(VifRuntimeState.MicroLaunchJustStarted),
                    nameof(VifRuntimeState.DmaCompletionPendingFlag), nameof(VifRuntimeState.DmaSourceChainPause),
                    nameof(VifRuntimeState.WaitingExecCommandValid), nameof(VifRuntimeState.WaitingExecCommand),
                    nameof(VifRuntimeState.VuFinishScheduled), nameof(VifRuntimeState.QueuedVuUnpackCalls),
                    nameof(VifRuntimeState.PendingMpg), nameof(VifRuntimeState.MpgWordIndex),
                    nameof(VifRuntimeState.MpgWordsRemaining), nameof(VifRuntimeState.PendingUnpack),
                    nameof(VifRuntimeState.UnpackWordIndex), nameof(VifRuntimeState.UnpackWordsRemaining),
                    nameof(VifRuntimeState.UnpackPayloadBytes), nameof(VifRuntimeState.UnpackPayloadOffset),
                    nameof(VifRuntimeState.ActiveWordInQword), nameof(VifRuntimeState.StreamWordOffset),
                    nameof(VifRuntimeState.UnpackVectorCount), nameof(VifRuntimeState.UnpackSourceVectorCount),
                    nameof(VifRuntimeState.UnpackZeroExtend), nameof(VifRuntimeState.LastCommitValid),
                };
                foreach (string n in zero32)
                    x.MovMem32Imm32(RBX, Off(n), 0);
                x.Xor32RegReg(RAX, RAX);
                string[] zero64 =
                {
                    nameof(VifRuntimeState.StalledInterruptSetTicks), nameof(VifRuntimeState.VuBlockWaitSetTicks),
                    nameof(VifRuntimeState.DirectCommandCount), nameof(VifRuntimeState.DirectQwordCount),
                };
                foreach (string n in zero64)
                    x.MovMem64(RBX, Off(n), RAX);
                // The VU start queue: resume flags, addresses, TOP and ITOP (64 entries each).
                int resumeQ = Off(nameof(VifRuntimeState.QueuedVuResume));
                int addressQ = Off(nameof(VifRuntimeState.QueuedVuAddress));
                int topQ = Off(nameof(VifRuntimeState.QueuedVuTop));
                int itopQ = Off(nameof(VifRuntimeState.QueuedVuItop));
                for (int o = 0; o < 64; o += 8) x.MovMem64(RBX, resumeQ + o, RAX);
                for (int o = 0; o < 256; o += 8) x.MovMem64(RBX, addressQ + o, RAX);
                for (int o = 0; o < 128; o += 8) x.MovMem64(RBX, topQ + o, RAX);
                for (int o = 0; o < 128; o += 8) x.MovMem64(RBX, itopQ + o, RAX);
                x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.UnpackStartAligned)), 4);
                x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.LastLoggedStat)), -1);
                Commit();                                                    // Reset()'s own
                for (int i = 0; i < kept.Length; i++)
                {
                    x.Mov32(RAX, RBP, S_Saved + i * 4);
                    x.MovMem32(RBX, kept[i], RAX);
                }
                if (id == 1)
                {
                    // SetPath3Masked(false): the parser's MSKPATH3 unmask.
                    x.Xor32RegReg(RAX, RAX);
                    EmitMskpath3(x);
                    Commit();
                    // Dmac.ScheduleVif1Resume: DMA1 still owns its transfer.
                    x.MovReg32Imm32(RCX, 1);
                    x.MovReg64Imm64(RAX, DmacNative.ScheduleAtomicResumeEntry);
                    x.CallReg(RAX);
                }
                else
                    Commit();
                done.Add(x.JmpRel32Placeholder());
            }
            x.PatchRel32(notRst, x.Position);
            // FBK: the force break drops the command in progress.
            x.Test32Imm(RDX, 2);
            int notFbk = x.JzRel32Placeholder();
            x.MovMem32Imm32(RBX, St.StalledForceBreak, 1);
            x.MovMem32Imm32(RBX, St.Vps, (int)VpsIdle);
            foreach (string n in new[]
            {
                nameof(VifRuntimeState.PendingCommandWords), nameof(VifRuntimeState.PendingDirect),
                nameof(VifRuntimeState.PendingDirectHl), nameof(VifRuntimeState.PendingDirectQwc),
                nameof(VifRuntimeState.PendingInterruptStall), nameof(VifRuntimeState.DirectWordCount),
                nameof(VifRuntimeState.PayloadIndex), nameof(VifRuntimeState.PendingMpg),
                nameof(VifRuntimeState.MpgWordsRemaining), nameof(VifRuntimeState.PendingUnpack),
                nameof(VifRuntimeState.UnpackWordsRemaining),
            })
                x.MovMem32Imm32(RBX, Off(n), 0);
            x.PatchRel32(notFbk, x.Position);
            // STP.
            x.Mov32(RDX, RBP, S_Value);
            x.Test32Imm(RDX, 4);
            int notStp = x.JzRel32Placeholder();
            x.MovMem32Imm32(RBX, St.StalledStop, 1);
            x.PatchRel32(notStp, x.Position);
            // STC: the stalls acknowledged; the retained input resumes, then the DMA it gates.
            x.Test32Imm(RDX, 8);
            int notStc = x.JzRel32Placeholder();
            {
                x.Xor32RegReg(RAX, RAX);
                x.MovMem64(RBX, Off(nameof(VifRuntimeState.StalledInterruptSetTicks)), RAX);
                foreach (string n in new[]
                {
                    nameof(VifRuntimeState.StalledStop), nameof(VifRuntimeState.StalledForceBreak),
                    nameof(VifRuntimeState.StalledInterrupt), nameof(VifRuntimeState.InterruptDetected),
                    nameof(VifRuntimeState.PendingInterruptStall), nameof(VifRuntimeState.StatErr0),
                    nameof(VifRuntimeState.StatErr1),
                })
                    x.MovMem32Imm32(RBX, Off(n), 0);
                // ScheduleDeferredResume (no delay: ResumeDeferredInput now).
                var noResume = new List<int>();
                x.CmpMem32Imm8(RBX, St.DeferredResumeScheduled, 0);
                noResume.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(RBX, St.WaitingExecCommandValid, 0);
                int owed = x.JnzRel32Placeholder();
                x.Mov32(RAX, RBX, St.DeferredInputRead);
                x.Cmp32(RAX, RBX, St.DeferredInputCount);
                int owed2 = x.JlRel32Placeholder();
                x.CmpMem32Imm8(RBX, St.DmaCompletionPendingFlag, 0);
                noResume.Add(x.JzRel32Placeholder());
                x.PatchRel32(owed, x.Position);
                x.PatchRel32(owed2, x.Position);
                x.CmpMem32Imm8(RBX, St.DeferredWaitForVu, 0);
                int notWaiting = x.JzRel32Placeholder();
                if (vu1Run != 0)
                {
                    x.MovReg64Imm64(RAX, vu1Run);
                    x.CmpMem32Imm8(RAX, VuRunningOffset, 0);                // IsVuMicroBlockedForVif
                    noResume.Add(x.JnzRel32Placeholder());
                }
                x.PatchRel32(notWaiting, x.Position);
                x.MovMem32Imm32(RBX, St.DeferredResumeScheduled, 1);
                x.MovReg64Imm64(RAX, (long)(ResumeDeferredCell + id));
                x.Mov64(RAX, RAX, 0);
                x.Test64RegReg(RAX, RAX);
                int haveResume = x.JnzRel32Placeholder();
                x.MovReg64Imm64(RAX, id == 0 ? Vif.NativeVif0ResumeDeferredEntry : Vif.NativeVif1ResumeDeferredEntry);
                x.PatchRel32(haveResume, x.Position);
                x.CallReg(RAX);
                foreach (int j in noResume) x.PatchRel32(j, x.Position);
                // Dmac.ResumeVif(id), Dmac.ResumeMfifoDrain().
                x.MovReg32Imm32(RCX, id);
                Resume(RCX);
                x.MovReg64Imm64(RAX, (long)Dmac.Native);
                x.Mov32(RCX, RAX, (int)Marshal.OffsetOf<Dmac.DmacRuntimeState>(nameof(Dmac.DmacRuntimeState.MfifoDrainChannel)));
                x.MovReg32Reg32(RAX, RCX);
                x.Sub32Imm(RAX, 1);
                x.Cmp32Imm(RAX, 1);
                int noDrain = x.JaRel32Placeholder();                        // not 1 or 2
                Resume(RCX);
                x.PatchRel32(noDrain, x.Position);
            }
            x.PatchRel32(notStc, x.Position);
            Commit();
            done.Add(x.JmpRel32Placeholder());

            // ---- STAT: the FIFO direction (FDR); VIF0's takes nothing ----
            x.PatchRel32(stat, x.Position);
            if (id == 0)
            {
                Commit();
                done.Add(x.JmpRel32Placeholder());
            }
            else
            {
            x.MovReg32Reg32(RAX, RDX);
            x.Shr32Imm(RAX, 23);
            x.And32Imm(RAX, 1);
            x.Cmp32(RAX, RBX, St.FifoDirectionRead);
            int unchanged = x.JeRel32Placeholder();
            x.MovMem32(RBX, St.FifoDirectionRead, RAX);
            x.Test32RegReg(RAX, RAX);
            int toVif = x.JzRel32Placeholder();
            // Reading: FQC is the GS image download's backlog (the GS's own query).
            x.MovReg64Imm64(RAX, Vif.NativeGsDownloadQwordsEntry);
            x.CallReg(RAX);
            x.Mov32(RCX, RBX, Off(nameof(VifRuntimeState.MaxFqc)));
            x.Cmp32RegReg(RAX, RCX);
            x.Cmova32RegReg(RAX, RCX);
            int setFqc = x.JmpRel32Placeholder();
            x.PatchRel32(toVif, x.Position);
            x.Xor32RegReg(RAX, RAX);
            x.PatchRel32(setFqc, x.Position);
            x.MovMem32(RBX, St.Fqc, RAX);
            // The direction change may unblock a started DMA1.
            x.MovReg32Imm32(RCX, 1);
            Resume(RCX);
            x.PatchRel32(unchanged, x.Position);
            Commit();
            done.Add(x.JmpRel32Placeholder());
            }

            // ---- VU1 on its thread: the managed switch ----
            foreach (int j in managed) x.PatchRel32(j, x.Position);
            x.Mov32(RDX, RBP, S_Value);
            x.MovReg64Imm64(RAX, Vif.NativeVif1WriteRegisterEntry);        // VIF1's only
            x.CallReg(RAX);

            foreach (int j in done) x.PatchRel32(j, x.Position);
            x.Add64Imm(X64Reg.RSP, StoreFrame);
            x.Pop(R15); x.Pop(R14); x.Pop(R13); x.Pop(R12);
            x.Pop(RDI); x.Pop(RSI); x.Pop(RBP); x.Pop(RBX);
            x.Ret();

            // ---- uint VifLoad(ECX reg) ----
            // Every register is the unit's emitted read routine, but VIF1's STAT in reverse-FIFO
            // mode: BuildStat with FQC the GS image download's backlog (the GS's own query).
            int loadEntry = x.Position;
            if (id == 0)
            {
                x.SubRspImm32(0x28);
                x.And32Imm(RCX, 0x1FF);
                x.Lea64(RDX, X64Reg.RSP, 0x20);
                x.MovReg64Imm64(RAX, unitRead[0]);
                x.CallReg(RAX);
                x.Mov32(RAX, X64Reg.RSP, 0x20);
                x.AddRspImm32(0x28);
                x.Ret();
            }
            else
            {
                int maxFqc = state->MaxFqc;
                x.SubRspImm32(0x28);
                x.And32Imm(RCX, 0x1FF);
                x.Cmp32Imm(RCX, REG_STAT);
                int plain = x.JnzRel32Placeholder();
                x.MovReg64Imm64(R11, stateBase);
                x.CmpMem32Imm8(R11, St.FifoDirectionRead, 0);
                int plain2 = x.JzRel32Placeholder();
                x.MovReg64Imm64(RAX, Vif.NativeGsDownloadQwordsEntry);
                x.CallReg(RAX);
                x.MovMem32(X64Reg.RSP, 0x20, RAX);
                x.MovReg64Imm64(R11, stateBase);
                EmitBuildStat(x, state, 1, maxFqc);
                x.And32Imm(RAX, ~(0x1F << STAT_FQC_SHIFT));
                x.Mov32(R8, X64Reg.RSP, 0x20);
                x.MovReg32Imm32(R9, maxFqc);
                x.Cmp32Imm(R8, 0);
                x.Cmovl32RegReg(R8, R9);                                     // past int.MaxValue
                x.Cmp32RegReg(R8, R9);
                x.Cmovg32RegReg(R8, R9);
                x.And32Imm(R8, 0x1F);
                x.Shl32Imm(R8, STAT_FQC_SHIFT);
                x.Or32RegReg(RAX, R8);
                int loaded = x.JmpRel32Placeholder();
                x.PatchRel32(plain, x.Position);
                x.PatchRel32(plain2, x.Position);
                x.Lea64(RDX, X64Reg.RSP, 0x20);
                x.MovReg64Imm64(RAX, unitRead[id]);
                x.CallReg(RAX);
                x.Mov32(RAX, X64Reg.RSP, 0x20);
                x.PatchRel32(loaded, x.Position);
                x.AddRspImm32(0x28);
                x.Ret();
            }

            System.IntPtr code = JITx86ExecutableMemory.AllocateRaw(x.Code.ToArray());
            JITx86ExecutableMemory.NameRegionLabels(code, id == 0 ? "VIF0 store" : "VIF1 store", new[] { "store", "load" }, new[] { 0, loadEntry });
            VifStoreCells[id] = (long)code;
            VifLoadCells[id] = (long)code + loadEntry;
        }
    }
}
