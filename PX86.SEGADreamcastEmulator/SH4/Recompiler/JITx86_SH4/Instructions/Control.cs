#nullable disable
using ISA = PX86.SH4;
using static global::PX86.SEGADreamcastEmulator.SH4.SH4;

namespace PX86.SEGADreamcastEmulator.SH4
{
    public static unsafe partial class JITx86
    {
        public static partial class Instructions
        {
            // Control and system registers, exceptions and standby.
            public static class Control
            {
                private const X64Reg RAX = X64Reg.RAX, RCX = X64Reg.RCX, RDX = X64Reg.RDX;
                private const X64Reg R8 = X64Reg.R8, R9 = X64Reg.R9, R11 = X64Reg.R11;
                private const X64Reg Bank = X64RegPlan.Bank, State = X64RegPlan.RunState, T = X64RegPlan.TFlag;

                private static int Off(int bankRegister) => bankRegister * 4;

                // The architectural SR: the bank's copy with T from its register.
                internal static void EmitReadSR(X64Emitter x, X64Reg dst)
                {
                    x.Mov32(dst, Bank, Off(SR));
                    x.And32Imm(dst, ~1);
                    x.Or32RegReg(dst, T);
                }

                // SR = EAX: T, the register banks (R0-7 trade places when MD and RB select the
                // other one), the mode bits blocks are compiled for, and whether an interrupt is
                // accepted now. Uses ECX, EDX, R8, R9 and XMM0-3.
                internal static void EmitWriteSR(X64Emitter x)
                {
                    x.And32Imm(RAX, (int)SR_MASK);
                    x.Mov32(RCX, Bank, Off(SR));
                    x.MovMem32(Bank, Off(SR), RAX);
                    x.MovReg32Reg32(T, RAX);
                    x.And32Imm(T, 1);

                    // MD is bit 30 and RB bit 29: (v << 1) & v keeps bit 30 when both are set.
                    x.Lea32BaseIndexDisp(RDX, RAX, RAX, 0);
                    x.And32RegReg(RDX, RAX);
                    x.Lea32BaseIndexDisp(R8, RCX, RCX, 0);
                    x.And32RegReg(R8, RCX);
                    x.Xor32RegReg(RDX, R8);
                    x.Test32Imm(RDX, (int)SR_MD);
                    int sameBank = x.JzRel32Placeholder();
                    x.MovdquLoad(0, Bank, Off(R0));
                    x.MovdquLoad(1, Bank, Off(R4));
                    x.MovdquLoad(2, Bank, Off(R0_BANK));
                    x.MovdquLoad(3, Bank, Off(R4_BANK));
                    x.MovdquStore(Bank, Off(R0), 2);
                    x.MovdquStore(Bank, Off(R4), 3);
                    x.MovdquStore(Bank, Off(R0_BANK), 0);
                    x.MovdquStore(Bank, Off(R4_BANK), 1);
                    x.PatchRel32(sameBank, x.Position);

                    // Mode: FD (bit 15) to bit 2, user (MD clear) to bit 3.
                    x.MovReg32Reg32(RDX, RAX);
                    x.Shr32Imm(RDX, 13);
                    x.And32Imm(RDX, (int)ModeFD);
                    x.MovReg32Reg32(R8, RAX);
                    x.Not32(R8);
                    x.Shr32Imm(R8, 27);
                    x.And32Imm(R8, (int)ModeUser);
                    x.Or32RegReg(RDX, R8);
                    x.Mov32(R8, State, RunStateModeOffset);
                    x.And32Imm(R8, ~(int)(ModeFD | ModeUser));
                    x.Or32RegReg(R8, RDX);
                    x.MovMem32(State, RunStateModeOffset, R8);

                    // The page tables of the mode.
                    x.Mov64(X86BlockEmitter.ChainTlbMapReg, State, RunStatePrivilegedTablePtrOffset);
                    x.Test32Imm(RAX, (int)SR_MD);
                    int privileged = x.JnzRel32Placeholder();
                    x.Mov64(X86BlockEmitter.ChainTlbMapReg, State, RunStateUserTablePtrOffset);
                    x.PatchRel32(privileged, x.Position);
                    x.MovMem64(State, RunStateTablePtrOffset, X86BlockEmitter.ChainTlbMapReg);

                    // Accepted: priority above IMASK, BL clear.
                    x.MovReg32Reg32(RDX, RAX);
                    x.Shr32Imm(RDX, 4);
                    x.And32Imm(RDX, 15);
                    x.Cmp32(RDX, State, RunStatePendingLevelOffset);
                    x.SetccReg8(0x9C, RDX);                     // IMASK < level
                    x.Test32Imm(RAX, (int)SR_BL);
                    x.SetccReg8(0x94, R8);
                    x.And32RegReg(RDX, R8);
                    x.MovMem8FromReg8(State, RunStatePendingInterruptOffset, RDX);
                }

                // FR0-15 and XF0-15 trade places.
                internal static void EmitSwapFloatBanks(X64Emitter x)
                {
                    for (int n = 0; n < 16; n += 8)
                    {
                        x.MovdquLoad(0, Bank, Off(FR0 + n));
                        x.MovdquLoad(1, Bank, Off(FR0 + n + 4));
                        x.MovdquLoad(2, Bank, Off(XF0 + n));
                        x.MovdquLoad(3, Bank, Off(XF0 + n + 4));
                        x.MovdquStore(Bank, Off(FR0 + n), 2);
                        x.MovdquStore(Bank, Off(FR0 + n + 4), 3);
                        x.MovdquStore(Bank, Off(XF0 + n), 0);
                        x.MovdquStore(Bank, Off(XF0 + n + 4), 1);
                    }
                }

                // FPSCR = EAX: the bank FR selects, the mode bits, and the host's rounding and
                // denormal modes. Writing the value it already holds changes nothing.
                internal static void EmitWriteFPSCR(X64Emitter x)
                {
                    x.And32Imm(RAX, (int)FPSCR_MASK);
                    x.Mov32(RCX, Bank, Off(FPSCR));
                    x.Xor32RegReg(RCX, RAX);
                    int unchanged = x.JzRel32Placeholder();
                    x.MovMem32(Bank, Off(FPSCR), RAX);
                    x.Test32Imm(RCX, (int)FPSCR_FR);
                    int sameBank = x.JzRel32Placeholder();
                    EmitSwapFloatBanks(x);
                    x.PatchRel32(sameBank, x.Position);

                    // Mode: SZ (bit 20) to bit 0, PR (bit 19) to bit 1.
                    x.MovReg32Reg32(RDX, RAX);
                    x.Shr32Imm(RDX, 20);
                    x.And32Imm(RDX, (int)ModeSZ);
                    x.MovReg32Reg32(R8, RAX);
                    x.Shr32Imm(R8, 18);
                    x.And32Imm(R8, (int)ModePR);
                    x.Or32RegReg(RDX, R8);
                    x.Mov32(R8, State, RunStateModeOffset);
                    x.And32Imm(R8, ~(int)(ModeSZ | ModePR));
                    x.Or32RegReg(R8, RDX);
                    x.MovMem32(State, RunStateModeOffset, R8);

                    // As SyncX86State derives it.
                    x.MovReg32Imm32(RDX, 0x1F80);
                    x.Test32Imm(RAX, (int)FPSCR_DN);
                    int keepDenormals = x.JzRel32Placeholder();
                    x.Or32Imm(RDX, 0x8040);
                    x.PatchRel32(keepDenormals, x.Position);
                    x.And32Imm(RAX, (int)FPSCR_RM);
                    x.Cmp32Imm(RAX, 1);
                    int nearest = x.JnzRel32Placeholder();
                    x.Or32Imm(RDX, 0x6000);
                    x.PatchRel32(nearest, x.Position);
                    x.MovMem32(State, RunStateMxcsrOffset, RDX);
                    x.Ldmxcsr(State, RunStateMxcsrOffset);
                    x.PatchRel32(unchanged, x.Position);
                }

                // After a write to SR or FPSCR the block goes on only if it is still the mode it
                // is compiled for and nothing asks for attention; otherwise the dispatcher takes
                // over right after the instruction.
                private static void EmitModeCheck(X64Emitter x, X64RegPlan p, bool statusRegister)
                {
                    uint mode = p.CurrentMode;
                    int pending = p.PendingCountCycles, next = p.CurrentInstructionIndex + 1, target = p.ContinuationIndex;
                    byte continuation = p.Continuation;
                    x.CmpMem32Imm32(State, RunStateModeOffset, (int)mode);
                    int otherMode = x.JnzRel32Placeholder();
                    x.CmpMem16Imm8(State, RunStatePendingInterruptOffset, 0);
                    int attention = x.JnzRel32Placeholder();
                    x.AddColdPath(otherMode, c =>
                    {
                        // Leaving privileged mode may end what can run compiled (RunX86 decides).
                        if (statusRegister) c.MovMem8Imm8(State, RunStateChainStopOffset, 1);
                        c.PatchRel32(attention, c.Position);
                        X86BlockEmitter.EmitRetireCount(c, p, pending + 1);
                        X86BlockEmitter.EmitContinuation(c, p, continuation, continuation == ContinueIndex ? target : next);
                    });
                }

                private static int StatusField(ref ISA.ICacheEntry op) =>
                    op.Form switch { 1 => GBR, 2 => VBR, 3 => SSR, 4 => SPC, 5 => DBR, _ => R0_BANK + (int)op.Reg1 };

                private static void EmitToBank(X64Emitter x, X64RegPlan p, int guest, int register) =>
                    x.MovMem32(Bank, Off(register), GprCache.Source32(x, p, guest, RAX));

                private static void EmitFromBank(X64Emitter x, X64RegPlan p, int guest, int register)
                {
                    X64Reg t = GprCache.TargetFor(p, guest);
                    if (register == SR) EmitReadSR(x, t);
                    else x.Mov32(t, Bank, Off(register));
                    GprCache.Write32(x, p, guest, t);
                }

                public static void Emitx86_LDC(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    if (op.Form != 0) { EmitToBank(x, p, (int)op.Reg0, StatusField(ref op)); return; }
                    GprCache.Read32(x, p, RAX, (int)op.Reg0);
                    GprCache.Clear(p);
                    EmitWriteSR(x);
                    EmitModeCheck(x, p, true);
                }

                public static void Emitx86_STC(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) =>
                    EmitFromBank(x, p, op.Form == 7 ? (int)op.Reg1 : (int)op.Reg0, op.Form switch
                    {
                        0 => SR, 1 => GBR, 2 => VBR, 3 => SSR, 4 => SPC, 5 => SGR, 6 => DBR, _ => R0_BANK + (int)op.Reg0
                    });

                public static void Emitx86_LDS(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    if (op.Form != 4)
                    {
                        EmitToBank(x, p, (int)op.Reg0, op.Form switch { 0 => MACH, 1 => MACL, 2 => PR, _ => FPUL });
                        return;
                    }
                    GprCache.Read32(x, p, RAX, (int)op.Reg0);
                    EmitWriteFPSCR(x);
                    EmitModeCheck(x, p, false);
                }

                public static void Emitx86_STS(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) =>
                    EmitFromBank(x, p, (int)op.Reg0, op.Form switch { 0 => MACH, 1 => MACL, 2 => PR, 3 => FPUL, _ => FPSCR });

                // LDC.L @Rm+,SR and LDS.L @Rm+,FPSCR; the other forms are plain loads.
                public static void Emitx86_LOAD(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    bool status = op.Index == ISA.OpIndexes.ASM_LDC_L;
                    if (op.Form != (status ? 0 : 4)) { SH4.Emitx86_MEMORY(x, p, ref op); return; }
                    int m = (int)op.Reg0;
                    GprCache.Read32(x, p, RDX, m);
                    GprCache.Clear(p);
                    int[] rare = { SH4.EmitLookup(x, false, 2) };
                    x.Mov32BaseIndex(RAX, R11, RDX);
                    int loaded = x.Position;
                    x.AddMem32Imm32(Bank, Off(m), 4);
                    if (status) EmitWriteSR(x); else EmitWriteFPSCR(x);
                    EmitModeCheck(x, p, status);
                    SH4.EmitComposite(x, p, rare, (c, call) =>
                    {
                        call(_chainHwLoad[2]);
                        c.Mov32(RAX, State, RunStateIoValueOffset);
                    }, loaded);
                }

                public static void Emitx86_SETS(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) =>
                    x.OrMem32Imm32(Bank, Off(SR), 2);

                public static void Emitx86_CLRS(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) =>
                    x.AndMem32Imm32(Bank, Off(SR), ~2);

                // The UTLB entry is the MMU's: a device access like a register write.
                public static void Emitx86_LDTLB(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    GprCache.Clear(p);
                    SH4.EmitComposite(x, p, new[] { x.JmpRel32Placeholder() }, (c, call) => call(_chainLoadTLB));
                    p.ForgetResolvedBases();
                }

                // Standby: the link finds isParked and lets the clock run.
                public static void Emitx86_SLEEP(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    x.MovMem8Imm8(State, RunStateIsParkedOffset, 1);
                    x.MovMem8Imm8(State, RunStateChainStopOffset, 1);
                    X86BlockEmitter.EmitRetireCount(x, p, p.PendingCountCycles + 1);
                    X86BlockEmitter.EmitContinuation(x, p, p.Continuation, p.Continuation == ContinueIndex ? p.ContinuationIndex : p.CurrentInstructionIndex + 1);
                }

                // The instruction raises: to the chain's exception entry with its index and, in a
                // delay slot, its branch.
                internal static void EmitRaise(X64Emitter x, X64RegPlan p, int result)
                {
                    X86BlockEmitter.EmitRetireCount(x, p, p.PendingCountCycles);
                    x.MovReg32Imm32(RAX, result);
                    x.MovReg32Imm32(R8, p.CurrentInstructionIndex);
                    x.MovReg32Imm32(R9, p.DelaySlotBranchIndex);
                    x.JmpAbsoluteRel32(_chainExceptionPtr);
                }

                public static void Emitx86_TRAPA(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    x.MovMem32Imm32(State, RunStateTraOffset, (int)op.Reg0 << 2);
                    EmitRaise(x, p, ExceptionCode - (int)EXPEVT_TRAPA);
                }
            }
        }
    }
}
