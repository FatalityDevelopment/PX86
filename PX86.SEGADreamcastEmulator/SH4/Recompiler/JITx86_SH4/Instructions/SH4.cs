#nullable disable
using ISA = PX86.SH4;
using static global::PX86.SEGADreamcastEmulator.SH4.SH4;

namespace PX86.SEGADreamcastEmulator.SH4
{
    public static unsafe partial class JITx86
    {
        public static partial class Instructions
        {
            // One memory access of an instruction, in bank register numbers.
            internal struct MemoryAccess
            {
                public bool Store;
                public int Bits;            // 8, 16, 32, or 64 (an FPU register pair)
                public int Base, Index;     // address = Base + Index (-1 none) + Displacement
                public int Displacement;
                public int Data;
                // Base += Adjust after the access (@Rm+, @-Rn).
                public int Adjust;
            }

            // A straight run of accesses through one base register (X86BlockBuilder), as offsets
            // from the base's value at its first instruction.
            internal struct BaseRun
            {
                public int Low, High;       // bytes the run touches
                public int Last;            // index of its last access
                public int AlignOffset, AlignMask;
                public bool Stores;
            }

            // The integer instruction set and every memory access.
            public static partial class SH4
            {
                private const X64Reg RAX = X64Reg.RAX, RCX = X64Reg.RCX, RDX = X64Reg.RDX;
                private const X64Reg R8 = X64Reg.R8, R9 = X64Reg.R9, R10 = X64Reg.R10, R11 = X64Reg.R11;
                private const X64Reg Bank = X64RegPlan.Bank, T = X64RegPlan.TFlag;

                // x64 condition codes.
                internal const int CcO = 0, CcB = 2, CcAE = 3, CcE = 4, CcNE = 5, CcA = 7, CcGE = 13, CcG = 15;

                private static int Off(int bankRegister) => bankRegister * 4;

                // SR.T = the condition the host flags hold; a branch right after reads the flags.
                internal static void SetT(X64Emitter x, X64RegPlan p, int cc)
                {
                    x.SetccReg8((byte)(0x90 | cc), T);
                    p.FlagsCc = cc;
                    p.FlagsPosition = x.Position;
                }

                //================================================================ Moves
                public static void Emitx86_NOP(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) { }

                public static void Emitx86_MOV(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    int n = (int)op.Reg1, m = (int)op.Reg0;
                    if (op.Form != 0) { GprCache.WriteImm(x, p, n, (sbyte)op.Reg0); return; }
                    int s = GprCache.HostIndexOf(p, m);
                    if (s >= 0) { GprCache.Write32(x, p, n, GprCache.Hosts[s]); return; }
                    X64Reg t = GprCache.TargetFor(p, n);
                    x.Mov32(t, Bank, Off(m));
                    GprCache.Write32(x, p, n, t);
                }

                public static void Emitx86_MOVA(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) =>
                    GprCache.WriteImm(x, p, R0, (int)(((p.BlockMode & ~ModeFlags) + (uint)p.CurrentInstructionIndex * 2 + 4 & ~3u) + op.Reg0 * 4));

                public static void Emitx86_MOVT(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) =>
                    GprCache.Write32(x, p, (int)op.Reg0, T);

                public static void Emitx86_SWAP_B(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    GprCache.Read32(x, p, RAX, (int)op.Reg0);
                    x.Rol16Imm8(RAX);
                    GprCache.Write32(x, p, (int)op.Reg1, RAX);
                }

                public static void Emitx86_SWAP_W(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    GprCache.Read32(x, p, RAX, (int)op.Reg0);
                    x.Rotate32Imm(0, RAX, 16);
                    GprCache.Write32(x, p, (int)op.Reg1, RAX);
                }

                public static void Emitx86_XTRCT(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    GprCache.Read32(x, p, RAX, (int)op.Reg1);
                    GprCache.Read32(x, p, RCX, (int)op.Reg0);
                    x.Shr32Imm(RAX, 16);
                    x.Shl32Imm(RCX, 16);
                    x.Or32RegReg(RAX, RCX);
                    GprCache.Write32(x, p, (int)op.Reg1, RAX);
                }

                public static void Emitx86_EXTS_B(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    int s = GprCache.HostIndexOf(p, (int)op.Reg0);
                    X64Reg t = GprCache.TargetFor(p, (int)op.Reg1);
                    if (s >= 0) x.Movsx32FromReg8(t, GprCache.Hosts[s]);
                    else x.Movsx32FromMem8(t, Bank, Off((int)op.Reg0));
                    GprCache.Write32(x, p, (int)op.Reg1, t);
                }

                public static void Emitx86_EXTS_W(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    int s = GprCache.HostIndexOf(p, (int)op.Reg0);
                    X64Reg t = GprCache.TargetFor(p, (int)op.Reg1);
                    if (s >= 0) x.Movsx32FromReg16(t, GprCache.Hosts[s]);
                    else x.Movsx32FromMem16(t, Bank, Off((int)op.Reg0));
                    GprCache.Write32(x, p, (int)op.Reg1, t);
                }

                public static void Emitx86_EXTU_B(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    int s = GprCache.HostIndexOf(p, (int)op.Reg0);
                    X64Reg t = GprCache.TargetFor(p, (int)op.Reg1);
                    if (s >= 0) x.Movzx32FromReg8(t, GprCache.Hosts[s]);
                    else x.Movzx32FromMem8(t, Bank, Off((int)op.Reg0));
                    GprCache.Write32(x, p, (int)op.Reg1, t);
                }

                public static void Emitx86_EXTU_W(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    int s = GprCache.HostIndexOf(p, (int)op.Reg0);
                    X64Reg t = GprCache.TargetFor(p, (int)op.Reg1);
                    if (s >= 0) x.Movzx32FromReg16(t, GprCache.Hosts[s]);
                    else x.Movzx32FromMem16(t, Bank, Off((int)op.Reg0));
                    GprCache.Write32(x, p, (int)op.Reg1, t);
                }

                //================================================================ Arithmetic / logic
                public static void Emitx86_ADD(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    int n = (int)op.Reg1;
                    if (op.Form == 0)
                    {
                        if (GprCache.InBank(p, n))
                        {
                            x.Add32MemReg(Bank, Off(n), GprCache.Source32(x, p, (int)op.Reg0, RAX));
                            return;
                        }
                        X64Reg t = GprCache.Modify(x, p, n);
                        GprCache.Add32(x, p, t, (int)op.Reg0);
                        GprCache.Write32(x, p, n, t);
                        return;
                    }
                    int imm = (sbyte)op.Reg0;
                    if (GprCache.InBank(p, n)) { x.AddMem32Imm32(Bank, Off(n), imm); return; }
                    X64Reg v = GprCache.Modify(x, p, n);
                    x.Add32Imm(v, imm);
                    GprCache.Write32(x, p, n, v);
                }

                public static void Emitx86_SUB(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    X64Reg t = GprCache.Modify(x, p, (int)op.Reg1);
                    GprCache.Sub32(x, p, t, (int)op.Reg0);
                    GprCache.Write32(x, p, (int)op.Reg1, t);
                }

                public static void Emitx86_AND(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    int n = op.Form == 0 ? (int)op.Reg1 : R0;
                    X64Reg t = GprCache.Modify(x, p, n);
                    if (op.Form == 0) GprCache.And32(x, p, t, (int)op.Reg0);
                    else x.And32Imm(t, (int)op.Reg0);
                    GprCache.Write32(x, p, n, t);
                }

                public static void Emitx86_OR(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    int n = op.Form == 0 ? (int)op.Reg1 : R0;
                    if (op.Form == 0 && GprCache.InBank(p, n))
                    {
                        x.Or32MemReg(Bank, Off(n), GprCache.Source32(x, p, (int)op.Reg0, RAX));
                        return;
                    }
                    X64Reg t = GprCache.Modify(x, p, n);
                    if (op.Form == 0) GprCache.Or32(x, p, t, (int)op.Reg0);
                    else x.Or32Imm(t, (int)op.Reg0);
                    GprCache.Write32(x, p, n, t);
                }

                public static void Emitx86_XOR(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    int n = op.Form == 0 ? (int)op.Reg1 : R0;
                    X64Reg t = GprCache.Modify(x, p, n);
                    if (op.Form == 0) GprCache.Xor32(x, p, t, (int)op.Reg0);
                    else x.Xor32Imm(t, (int)op.Reg0);
                    GprCache.Write32(x, p, n, t);
                }

                public static void Emitx86_NOT(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    GprCache.Read32(x, p, RAX, (int)op.Reg0);
                    x.Not32(RAX);
                    GprCache.Write32(x, p, (int)op.Reg1, RAX);
                }

                public static void Emitx86_NEG(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    GprCache.Read32(x, p, RAX, (int)op.Reg0);
                    x.Neg32(RAX);
                    GprCache.Write32(x, p, (int)op.Reg1, RAX);
                }

                // T enters as CF (BT) and leaves from it.
                public static void Emitx86_ADDC(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    X64Reg t = GprCache.Modify(x, p, (int)op.Reg1);
                    x.Bt32Imm(T, 0);
                    GprCache.Adc32(x, p, t, (int)op.Reg0);
                    GprCache.Write32(x, p, (int)op.Reg1, t);
                    SetT(x, p, CcB);
                }

                public static void Emitx86_SUBC(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    X64Reg t = GprCache.Modify(x, p, (int)op.Reg1);
                    x.Bt32Imm(T, 0);
                    GprCache.Sbb32(x, p, t, (int)op.Reg0);
                    GprCache.Write32(x, p, (int)op.Reg1, t);
                    SetT(x, p, CcB);
                }

                public static void Emitx86_NEGC(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    x.Xor32RegReg(RAX, RAX);
                    x.Bt32Imm(T, 0);
                    GprCache.Sbb32(x, p, RAX, (int)op.Reg0);
                    GprCache.Write32(x, p, (int)op.Reg1, RAX);
                    SetT(x, p, CcB);
                }

                public static void Emitx86_ADDV(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    X64Reg t = GprCache.Modify(x, p, (int)op.Reg1);
                    GprCache.Add32(x, p, t, (int)op.Reg0);
                    GprCache.Write32(x, p, (int)op.Reg1, t);
                    SetT(x, p, CcO);
                }

                public static void Emitx86_SUBV(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    X64Reg t = GprCache.Modify(x, p, (int)op.Reg1);
                    GprCache.Sub32(x, p, t, (int)op.Reg0);
                    GprCache.Write32(x, p, (int)op.Reg1, t);
                    SetT(x, p, CcO);
                }

                public static void Emitx86_DT(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    int n = (int)op.Reg0;
                    if (GprCache.InBank(p, n)) x.AddMem32Imm32(Bank, Off(n), -1);
                    else
                    {
                        X64Reg t = GprCache.Modify(x, p, n);
                        x.Add32Imm(t, -1);
                        GprCache.Write32(x, p, n, t);
                    }
                    SetT(x, p, CcE);
                }

                //================================================================ Compares
                private static void EmitCompare(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op, int cc)
                {
                    GprCache.Cmp32(x, p, (int)op.Reg1, (int)op.Reg0);
                    SetT(x, p, cc);
                }

                public static void Emitx86_CMP_EQ(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    if (op.Form == 0) { EmitCompare(x, p, ref op, CcE); return; }
                    GprCache.Cmp32Imm(x, p, R0, (sbyte)op.Reg0);
                    SetT(x, p, CcE);
                }

                public static void Emitx86_CMP_GE(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) => EmitCompare(x, p, ref op, CcGE);
                public static void Emitx86_CMP_GT(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) => EmitCompare(x, p, ref op, CcG);
                public static void Emitx86_CMP_HI(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) => EmitCompare(x, p, ref op, CcA);
                public static void Emitx86_CMP_HS(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) => EmitCompare(x, p, ref op, CcAE);

                public static void Emitx86_CMP_PL(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    GprCache.Cmp32Imm(x, p, (int)op.Reg0, 0);
                    SetT(x, p, CcG);
                }

                public static void Emitx86_CMP_PZ(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    GprCache.Cmp32Imm(x, p, (int)op.Reg0, 0);
                    SetT(x, p, CcGE);
                }

                // T = a byte of Rm equals the same byte of Rn (the interpreter's zero-byte test).
                public static void Emitx86_CMP_STR(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    GprCache.Read32(x, p, RAX, (int)op.Reg0);
                    GprCache.Xor32(x, p, RAX, (int)op.Reg1);
                    x.Lea32(RCX, RAX, unchecked((int)0xFEFEFEFFu));
                    x.Not32(RAX);
                    x.And32RegReg(RAX, RCX);
                    x.Test32Imm(RAX, unchecked((int)0x80808080u));
                    SetT(x, p, CcNE);
                }

                public static void Emitx86_TST(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    if (op.Form == 0)
                    {
                        int n = (int)op.Reg1, m = (int)op.Reg0;
                        if (n == m) GprCache.Cmp32Imm(x, p, n, 0);
                        else
                        {
                            X64Reg a = GprCache.Source32(x, p, n, RAX);
                            X64Reg b = GprCache.Source32(x, p, m, RCX);
                            x.Test32RegReg(a, b);
                        }
                    }
                    else
                    {
                        int s = GprCache.HostIndexOf(p, R0);
                        if (s >= 0) x.Test32Imm(GprCache.Hosts[s], (int)op.Reg0);
                        else x.TestMem8Imm8(Bank, Off(R0), (byte)op.Reg0);
                    }
                    SetT(x, p, CcE);
                }

                public static void Emitx86_SETT(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) => x.MovReg32Imm32(T, 1);
                public static void Emitx86_CLRT(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) => x.Xor32RegReg(T, T);

                //================================================================ Shifts
                // Host shift group /0 ROL /1 ROR /2 RCL /3 RCR /4 SHL /5 SHR /7 SAR. The last bit
                // shifted out is CF, which is T.
                private static void EmitShiftOne(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op, byte group, bool carryIn)
                {
                    int n = (int)op.Reg0;
                    X64Reg t = GprCache.Modify(x, p, n);
                    if (carryIn) x.Bt32Imm(T, 0);
                    x.Rotate32Imm(group, t, 1);
                    GprCache.Write32(x, p, n, t);
                    SetT(x, p, CcB);
                }

                public static void Emitx86_ROTL(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) => EmitShiftOne(x, p, ref op, 0, false);
                public static void Emitx86_ROTR(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) => EmitShiftOne(x, p, ref op, 1, false);
                public static void Emitx86_ROTCL(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) => EmitShiftOne(x, p, ref op, 2, true);
                public static void Emitx86_ROTCR(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) => EmitShiftOne(x, p, ref op, 3, true);
                public static void Emitx86_SHLL(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) => EmitShiftOne(x, p, ref op, 4, false);
                public static void Emitx86_SHLR(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) => EmitShiftOne(x, p, ref op, 5, false);
                public static void Emitx86_SHAR(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) => EmitShiftOne(x, p, ref op, 7, false);

                private static void EmitShiftBy(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op, byte group, byte count)
                {
                    int n = (int)op.Reg0;
                    X64Reg t = GprCache.Modify(x, p, n);
                    x.Rotate32Imm(group, t, count);
                    GprCache.Write32(x, p, n, t);
                }

                public static void Emitx86_SHLL2(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) => EmitShiftBy(x, p, ref op, 4, 2);
                public static void Emitx86_SHLL8(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) => EmitShiftBy(x, p, ref op, 4, 8);
                public static void Emitx86_SHLL16(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) => EmitShiftBy(x, p, ref op, 4, 16);
                public static void Emitx86_SHLR2(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) => EmitShiftBy(x, p, ref op, 5, 2);
                public static void Emitx86_SHLR8(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) => EmitShiftBy(x, p, ref op, 5, 8);
                public static void Emitx86_SHLR16(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) => EmitShiftBy(x, p, ref op, 5, 16);

                // Left by Rm, or right by -Rm when Rm is negative. A negative Rm shifts right by
                // (~Rm & 31) + 1, so a count of 32 (Rm = -32, ...) fills as it must.
                private static void EmitDynamicShift(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op, bool arithmetic)
                {
                    int n = (int)op.Reg1;
                    GprCache.Read32(x, p, RCX, (int)op.Reg0);
                    X64Reg t = GprCache.Modify(x, p, n);
                    x.Test32RegReg(RCX, RCX);
                    int left = x.JnsRel32Placeholder();
                    x.Not32(RCX);
                    if (arithmetic) { x.Sar32Cl(t); x.Sar32Imm(t, 1); }
                    else { x.Shr32Cl(t); x.Shr32Imm(t, 1); }
                    int done = x.JmpRel32Placeholder();
                    x.PatchRel32(left, x.Position);
                    x.Shl32Cl(t);
                    x.PatchRel32(done, x.Position);
                    GprCache.Write32(x, p, n, t);
                }

                public static void Emitx86_SHAD(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) => EmitDynamicShift(x, p, ref op, true);
                public static void Emitx86_SHLD(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) => EmitDynamicShift(x, p, ref op, false);

                //================================================================ Multiply / divide
                public static void Emitx86_MUL_L(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    GprCache.Read32(x, p, RAX, (int)op.Reg0);
                    x.Imul32RegReg(RAX, GprCache.Source32(x, p, (int)op.Reg1, RCX));
                    x.MovMem32(Bank, Off(MACL), RAX);
                }

                public static void Emitx86_MULS_W(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    x.Movsx32FromMem16(RAX, Bank, Off((int)op.Reg0));
                    x.Movsx32FromMem16(RCX, Bank, Off((int)op.Reg1));
                    x.Imul32RegReg(RAX, RCX);
                    x.MovMem32(Bank, Off(MACL), RAX);
                }

                public static void Emitx86_MULU_W(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    x.Movzx32FromMem16(RAX, Bank, Off((int)op.Reg0));
                    x.Movzx32FromMem16(RCX, Bank, Off((int)op.Reg1));
                    x.Imul32RegReg(RAX, RCX);
                    x.MovMem32(Bank, Off(MACL), RAX);
                }

                public static void Emitx86_DMULS_L(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    x.Movsxd64FromMem32(RAX, Bank, Off((int)op.Reg0));
                    x.Movsxd64FromMem32(RCX, Bank, Off((int)op.Reg1));
                    EmitStoreProduct(x);
                }

                public static void Emitx86_DMULU_L(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    x.Mov32(RAX, Bank, Off((int)op.Reg0));
                    x.Mov32(RCX, Bank, Off((int)op.Reg1));
                    EmitStoreProduct(x);
                }

                // MACH:MACL = RAX * RCX (MACH is the lower bank word).
                private static void EmitStoreProduct(X64Emitter x)
                {
                    x.Imul64RegReg(RAX, RCX);
                    x.Rol64Imm(RAX, 32);
                    x.MovMem64(Bank, Off(MACH), RAX);
                }

                public static void Emitx86_CLRMAC(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) =>
                    x.MovMem64Imm32(Bank, Off(MACH), 0);

                public static void Emitx86_DIV0U(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    x.AndMem32Imm32(Bank, Off(SR), ~0x300);
                    x.Xor32RegReg(T, T);
                }

                public static void Emitx86_DIV0S(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    GprCache.Read32(x, p, RAX, (int)op.Reg1);
                    GprCache.Read32(x, p, RCX, (int)op.Reg0);
                    x.Shr32Imm(RAX, 31);
                    x.Shr32Imm(RCX, 31);
                    x.MovReg32Reg32(T, RAX);
                    x.Xor32RegReg(T, RCX);
                    x.Lea32BaseIndexScale(RAX, RAX, RCX, 1);       // Q | M << 1
                    x.Shl32Imm(RAX, 8);
                    x.Mov32(RCX, Bank, Off(SR));
                    x.And32Imm(RCX, ~0x300);
                    x.Or32RegReg(RAX, RCX);
                    x.MovMem32(Bank, Off(SR), RAX);
                }

                // One step of a division: Rn:T shifts left, then Rm is subtracted (Q == M) or
                // added, in 64 bits so that bit 32 is the carry or borrow either way.
                // Q = old sign ^ carry ^ M; T = (Q == M).
                public static void Emitx86_DIV1(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    int n = (int)op.Reg1;
                    GprCache.Read32(x, p, RAX, n);
                    GprCache.Read32(x, p, RCX, (int)op.Reg0);
                    x.Mov32(R8, Bank, Off(SR));
                    x.MovReg32Reg32(R9, RAX);
                    x.Shr32Imm(R9, 31);
                    x.Lea32BaseIndexScale(RAX, T, RAX, 1);          // (Rn << 1) | T
                    x.Shr32Imm(R8, 8);                              // bit 0 = Q, bit 1 = M
                    x.MovReg32Reg32(R10, R8);
                    x.Shr32Imm(R10, 1);
                    x.MovReg32Reg32(R11, R10);
                    x.Xor32RegReg(R10, R8);
                    x.And32Imm(R10, 1);
                    x.Add64Imm(R10, -1);                            // all ones: subtract
                    x.Xor64RegReg(RCX, R10);
                    x.Sub64RegReg(RCX, R10);
                    x.Add64RegReg(RAX, RCX);
                    GprCache.Write32(x, p, n, RAX);
                    x.Shr64Imm(RAX, 32);
                    x.And32Imm(RAX, 1);
                    x.Xor32RegReg(RAX, R9);                         // old sign ^ carry
                    x.MovReg32Reg32(T, RAX);
                    x.Xor32Imm(T, 1);
                    x.And32Imm(R11, 1);
                    x.Xor32RegReg(RAX, R11);
                    x.Shl32Imm(RAX, 8);
                    x.Mov32(R8, Bank, Off(SR));
                    x.And32Imm(R8, ~0x100);
                    x.Or32RegReg(RAX, R8);
                    x.MovMem32(Bank, Off(SR), RAX);
                }

                //================================================================ Memory
                // Every plain memory access in one description (the interpreter's addressing).
                internal static bool DecodeMemory(ref ISA.ICacheEntry op, uint mode, out MemoryAccess m)
                {
                    m = new MemoryAccess { Index = -1, Bits = 32 };
                    int r0 = (int)op.Reg0, r1 = (int)op.Reg1;
                    switch (op.Index)
                    {
                        case ISA.OpIndexes.ASM_MOV_B:
                        case ISA.OpIndexes.ASM_MOV_W:
                        {
                            int size = op.Index == ISA.OpIndexes.ASM_MOV_B ? 1 : 2;
                            int form = op.Form;
                            m.Bits = size * 8;
                            if (size == 2)
                            {
                                if (form == 8) return false;        // literal pool
                                if (form > 8) form--;
                            }
                            switch (form)
                            {
                                case 0: m.Store = true; m.Base = r1; m.Index = R0; m.Data = r0; return true;
                                case 1: m.Base = r0; m.Index = R0; m.Data = r1; return true;
                                case 2: m.Store = true; m.Base = r1; m.Data = r0; return true;
                                case 3: m.Store = true; m.Base = r1; m.Data = r0; m.Adjust = -size; return true;
                                case 4: m.Base = r0; m.Data = r1; return true;
                                case 5: m.Base = r0; m.Data = r1; m.Adjust = r0 != r1 ? size : 0; return true;
                                case 6: m.Store = true; m.Base = r1; m.Displacement = r0 * size; m.Data = R0; return true;
                                case 7: m.Base = r1; m.Displacement = r0 * size; m.Data = R0; return true;
                                case 8: m.Store = true; m.Base = GBR; m.Displacement = r0 * size; m.Data = R0; return true;
                                case 9: m.Base = GBR; m.Displacement = r0 * size; m.Data = R0; return true;
                            }
                            return false;
                        }
                        case ISA.OpIndexes.ASM_MOV_L:
                            switch (op.Form)
                            {
                                case 0: m.Store = true; m.Base = r1; m.Index = R0; m.Data = r0; return true;
                                case 1: m.Base = r0; m.Index = R0; m.Data = r1; return true;
                                case 2: m.Store = true; m.Base = r1; m.Data = r0; return true;
                                case 3: m.Store = true; m.Base = r1; m.Data = r0; m.Adjust = -4; return true;
                                case 4: m.Base = r0; m.Data = r1; return true;
                                case 5: m.Base = r0; m.Data = r1; m.Adjust = r0 != r1 ? 4 : 0; return true;
                                case 6: m.Store = true; m.Base = (int)op.Reg2; m.Displacement = r1 * 4; m.Data = r0; return true;
                                case 7: m.Base = r1; m.Displacement = r0 * 4; m.Data = (int)op.Reg2; return true;
                                case 9: m.Store = true; m.Base = GBR; m.Displacement = r0 * 4; m.Data = R0; return true;
                                case 10: m.Base = GBR; m.Displacement = r0 * 4; m.Data = R0; return true;
                            }
                            return false;
                        case ISA.OpIndexes.ASM_MOVCA_L:
                            m.Store = true; m.Base = r0; m.Data = R0; return true;
                        case ISA.OpIndexes.ASM_LDS_L:
                            m.Base = r0; m.Adjust = 4;
                            m.Data = op.Form switch { 0 => MACH, 1 => MACL, 2 => PR, _ => FPUL };
                            return op.Form < 4;             // FPSCR: Control.Emitx86_LOAD
                        case ISA.OpIndexes.ASM_STS_L:
                            m.Store = true; m.Base = r0; m.Adjust = -4;
                            m.Data = op.Form switch { 0 => MACH, 1 => MACL, 2 => PR, 3 => FPUL, _ => FPSCR };
                            return true;
                        case ISA.OpIndexes.ASM_LDC_L:
                            m.Base = r0; m.Adjust = 4;
                            m.Data = op.Form switch { 1 => GBR, 2 => VBR, 3 => SSR, 4 => SPC, 5 => DBR, _ => R0_BANK + r1 };
                            return op.Form != 0;            // SR: Control.Emitx86_LOAD
                        case ISA.OpIndexes.ASM_STC_L:
                            m.Store = true; m.Base = op.Form == 7 ? r1 : r0; m.Adjust = -4;
                            m.Data = op.Form switch { 0 => SR, 1 => GBR, 2 => VBR, 3 => SSR, 4 => SPC, 5 => SGR, 6 => DBR, _ => R0_BANK + r0 };
                            return true;
                        case ISA.OpIndexes.ASM_FMOV_S:
                        {
                            // 0 @(R0,Rm),FRn  1 FRm,@(R0,Rn)  2 @Rm,FRn  3 @Rm+,FRn  4 FRm,@Rn  5 FRm,@-Rn
                            bool pair = (mode & ModeSZ) != 0;
                            m.Bits = pair ? 64 : 32;
                            m.Store = op.Form is 1 or 4 or 5;
                            m.Base = m.Store ? r1 : r0;
                            if (op.Form < 2) m.Index = R0;
                            m.Adjust = op.Form == 3 ? m.Bits >> 3 : op.Form == 5 ? -(m.Bits >> 3) : 0;
                            int field = m.Store ? r0 : r1;
                            m.Data = !pair ? FR0 + field : (field & 1) == 0 ? FR0 + field : XF0 + (field & 0xE);
                            return true;
                        }
                    }
                    return false;
                }

                public static void Emitx86_MEMORY(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    // Literal-pool loads: the block owns the word, so its value is a constant --
                    // until a program uses the pool for variables, which are read in place.
                    if (TryGetPageLiteral(ref op, p.CurrentInstructionIndex, out int offset, out int bytes))
                    {
                        if (IsConstantLiteral(offset, bytes))
                        {
                            GprCache.WriteImm(x, p, (int)op.Reg1, (int)ReadLiteral(offset, bytes));
                            return;
                        }
                        X64Reg t = GprCache.TargetFor(p, (int)op.Reg1);
                        x.MovReg64Imm64(RCX, (long)_execRAM + offset);
                        if (bytes == 4) x.Mov32(t, RCX, 0);
                        else x.Movsx32FromMem16(t, RCX, 0);
                        GprCache.Write32(x, p, (int)op.Reg1, t);
                        return;
                    }
                    if (TryGetLiteralOffset(ref op, p.CurrentInstructionIndex, out offset, out _))
                    {
                        EmitOtherPageLiteral(x, p, ref op, offset);
                        return;
                    }
                    DecodeMemory(ref op, p.CurrentMode, out MemoryAccess m);

                    int index = p.CurrentInstructionIndex;
                    int alignBits = m.Bits == 8 ? 0 : m.Bits == 16 ? 1 : 2;

                    // A later access of a resolved run: the base's host address is in its slot
                    // (and still in R11 straight after another access through it). A run that did
                    // not resolve holds 0 and goes the rare way.
                    if (m.Index < 0 && m.Base < 16 && p.DelaySlotBranchIndex < 0 && index <= p.ResolvedUntil[m.Base])
                    {
                        int at = p.ResolvedOffset[m.Base] + m.Displacement + (m.Store ? m.Adjust : 0);
                        if (p.HostBase != m.Base)
                            x.Mov64(R11, X86BlockEmitter.FrameBase, LocalResolvedMemRsp + m.Base * 8);
                        x.Test64RegReg(R11, R11);
                        AddRarePath(x, p, x.JzRel32Placeholder(), 0, reusedBase: true);
                        p.HostBase = m.Base;
                        if (m.Store)
                        {
                            X64Reg data = RAX;
                            if (m.Data < 16) data = GprCache.Source32(x, p, m.Data, RAX);
                            else EmitStoreData(x, ref m);
                            switch (m.Bits)
                            {
                                case 8: x.MovMem8FromReg8(R11, at, data); break;
                                case 16: x.MovMem16FromReg16(R11, at, data); break;
                                case 32: x.MovMem32(R11, at, data); break;
                                default: x.MovMem64(R11, at, data); break;
                            }
                        }
                        else
                        {
                            X64Reg into = m.Data < 16 ? GprCache.TargetFor(p, m.Data) : RAX;
                            switch (m.Bits)
                            {
                                case 8: x.Movsx32FromMem8(into, R11, at); break;
                                case 16: x.Movsx32FromMem16(into, R11, at); break;
                                case 32: x.Mov32(into, R11, at); break;
                                default: x.Mov64(into, R11, at); break;
                            }
                            EmitLoadResult(x, p, ref m, into);
                        }
                        if (m.Adjust != 0)
                        {
                            if (GprCache.InBank(p, m.Base)) x.AddMem32Imm32(Bank, Off(m.Base), m.Adjust);
                            else
                            {
                                X64Reg moved = GprCache.Modify(x, p, m.Base);
                                x.Add32Imm(moved, m.Adjust);
                                GprCache.Write32(x, p, m.Base, moved);
                            }
                            p.ResolvedOffset[m.Base] += m.Adjust;
                        }
                        return;
                    }
                    p.HostBase = -1;

                    // EDX = the address.
                    int displacement = m.Displacement + (m.Store ? m.Adjust : 0);
                    if (m.Base < 16) GprCache.ReadAddress32(x, p, RDX, m.Base, displacement);
                    else
                    {
                        x.Mov32(RDX, Bank, Off(m.Base));
                        if (displacement != 0) x.Add32Imm(RDX, displacement);
                    }
                    if (m.Index >= 0) GprCache.Add32(x, p, RDX, m.Index);

                    // The first access of a run through one base resolves it for all of them.
                    BaseRun run = default;
                    bool seeds = m.Index < 0 && m.Base < 16 && p.DelaySlotBranchIndex < 0 &&
                        X86BlockBuilder.SelectMemoryBaseReuse(index, m.Base, p, out run);
                    if (seeds) x.MovMem64Imm32(X86BlockEmitter.FrameBase, LocalResolvedMemRsp + m.Base * 8, 0);
                    int misalignedPair = 0;
                    if (m.Bits == 64)
                    {
                        x.Test32Imm(RDX, 7);
                        misalignedPair = x.JnzRel32Placeholder();
                    }
                    AddRarePath(x, p, EmitLookup(x, m.Store || seeds && run.Stores, alignBits), misalignedPair, reusedBase: false);
                    if (seeds)
                    {
                        // Every access of the run inside this page, aligned: the base's host
                        // address serves them all.
                        x.Lea32(RCX, RDX, run.Low - displacement);
                        x.Lea32(R8, RDX, run.High - 1 - displacement);
                        x.Xor32RegReg(R8, RCX);
                        x.Test32Imm(R8, run.Stores || _paged ? ~0xFFF : ~0xFFFF);
                        int crossesPage = x.JnzRel32Placeholder();
                        int misaligned = 0;
                        if (run.AlignMask > (1 << alignBits) - 1 && m.Bits != 64)
                        {
                            x.Lea32(RCX, RDX, run.AlignOffset - displacement);
                            x.Test32Imm(RCX, run.AlignMask);
                            misaligned = x.JnzRel32Placeholder();
                        }
                        x.Lea64BaseIndexDisp(R8, R11, RDX, -displacement);
                        x.MovMem64(X86BlockEmitter.FrameBase, LocalResolvedMemRsp + m.Base * 8, R8);
                        x.PatchRel32(crossesPage, x.Position);
                        if (misaligned != 0) x.PatchRel32(misaligned, x.Position);
                        p.ResolvedUntil[m.Base] = run.Last;
                        p.ResolvedOffset[m.Base] = m.Adjust;
                    }

                    if (m.Store)
                    {
                        X64Reg value = RAX;
                        if (m.Data < 16) value = GprCache.Source32(x, p, m.Data, RAX);
                        else EmitStoreData(x, ref m);
                        switch (m.Bits)
                        {
                            case 8: x.MovMem8FromReg8BaseIndex(R11, RDX, value); break;
                            case 16: x.MovMem16FromReg16BaseIndex(R11, RDX, value); break;
                            case 32: x.MovMem32BaseIndex(R11, RDX, value); break;
                            default: x.MovMem64BaseIndex(R11, RDX, value); break;
                        }
                        if (m.Adjust != 0) GprCache.Write32(x, p, m.Base, RDX);
                        return;
                    }

                    X64Reg target = m.Data < 16 ? GprCache.TargetFor(p, m.Data) : RAX;
                    switch (m.Bits)
                    {
                        case 8: x.Movsx32FromMem8BaseIndex(target, R11, RDX); break;
                        case 16: x.Movsx32FromMem16BaseIndex(target, R11, RDX); break;
                        case 32: x.Mov32BaseIndex(target, R11, RDX); break;
                        default: x.Mov64BaseIndex(target, R11, RDX); break;
                    }
                    EmitLoadResult(x, p, ref m, target);
                    if (m.Adjust != 0)
                    {
                        x.Add32Imm(RDX, m.Adjust);
                        GprCache.Write32(x, p, m.Base, RDX);
                    }
                }

                // MOV @(disp,PC) into the next page of a mapped region: its address is known, where
                // that page is the page table says.
                private static void EmitOtherPageLiteral(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op, int offset)
                {
                    MemoryAccess m = LiteralAccess(ref op);
                    p.HostBase = -1;
                    x.MovReg32Imm32(RDX, (int)((p.BlockMode & ~ModeFlags) + (uint)offset));
                    AddRarePath(x, p, EmitLookup(x, false, m.Bits == 16 ? 1 : 2), 0, reusedBase: false);
                    X64Reg target = GprCache.TargetFor(p, m.Data);
                    if (m.Bits == 16) x.Movsx32FromMem16BaseIndex(target, R11, RDX);
                    else x.Mov32BaseIndex(target, R11, RDX);
                    EmitLoadResult(x, p, ref m, target);
                }

                private static MemoryAccess LiteralAccess(ref ISA.ICacheEntry op) => new MemoryAccess
                {
                    Bits = op.Index == ISA.OpIndexes.ASM_MOV_W ? 16 : 32, Data = (int)op.Reg1, Base = -1, Index = -1
                };

                private static void EmitLoadResult(X64Emitter x, X64RegPlan p, ref MemoryAccess m, X64Reg value)
                {
                    if (m.Data < 16) GprCache.Write32(x, p, m.Data, value);
                    else if (m.Bits == 64) x.MovMem64(Bank, Off(m.Data), value);
                    else x.MovMem32(Bank, Off(m.Data), value);
                }

                // R11 = the host address minus the guest's for the page EDX is in, from the load
                // or the store table. One read: a page with no entry -- hardware, a page that
                // holds code, unmapped -- and a misaligned address give 0. Returns the jump taken
                // then. Uses ECX.
                internal static int EmitLookup(X64Emitter x, bool store, int alignBits)
                {
                    byte pageShift = (byte)(store || _paged ? 12 : 16);
                    x.MovReg32Reg32(RCX, RDX);
                    if (alignBits == 0) x.Shr32Imm(RCX, pageShift);
                    else
                    {
                        x.Rotate32Imm(1, RCX, pageShift);
                        x.And32Imm(RCX, (1 << (32 - pageShift + alignBits)) - 1);
                    }
                    x.Mov64BaseIndexScale8Disp32(R11, X86BlockEmitter.ChainTlbMapReg, RCX, store ? FastLoadEntries * 8 : _paged ? PagedLoadIndex * 8 : 0);
                    x.Test64RegReg(R11, R11);
                    return x.JzRel32Placeholder();
                }

                private static void AddRarePath(X64Emitter x, X64RegPlan p, int entry, int entry1, bool reusedBase) =>
                    x.AddDeferredMemoryPath(new X64Emitter.DeferredMemoryPath
                    {
                        Kind = 1, Entry = entry, Entry1 = entry1, OpIndex = p.CurrentInstructionIndex, ReusedBase = reusedBase,
                        Mode = p.CurrentMode, PendingCount = p.PendingCountCycles, BranchIndex = p.DelaySlotBranchIndex,
                        Continuation = p.Continuation, ContinuationIndex = p.ContinuationIndex
                    });

                // The rare path of an instruction with more than one access, or a device call that
                // is not an access: 'slow' performs the whole instruction from the register bank,
                // each device call through 'call' (EDX = address, RAX = data; a fault leaves with
                // this instruction's index). The emitter must hold nothing in the GPR cache. With
                // resumeAt the path rejoins there, before the instruction's own end.
                internal static void EmitComposite(X64Emitter x, X64RegPlan p, int[] entries,
                    System.Action<X64Emitter, System.Action<long>> slow, int resumeAt = -1)
                {
                    int index = p.CurrentInstructionIndex, pending = p.PendingCountCycles, branch = p.DelaySlotBranchIndex;
                    int target = p.ContinuationIndex, end = x.Position;
                    byte continuation = p.Continuation;
                    x.AddColdPath(entries[0], c =>
                    {
                        for (int i = 1; i < entries.Length; i++) c.PatchRel32(entries[i], c.Position);
                        X86BlockEmitter.EmitRetireCount(c, p, pending);
                        c.MovMem32Imm32(X64RegPlan.RunState, RunStateGlobalIndexOffset, index);
                        var faults = new System.Collections.Generic.List<int>();
                        slow(c, routine =>
                        {
                            c.CallAbsoluteRel32(routine);
                            c.Test32RegReg(RAX, RAX);
                            faults.Add(c.JlRel32Placeholder());
                        });
                        int stop = -1;
                        c.CmpMem16Imm8(X64RegPlan.RunState, RunStatePendingInterruptOffset, 0);
                        if (resumeAt < 0) stop = c.JnzRel32Placeholder();
                        else
                        {
                            // The instruction finishes on the common path; the slice ends at the
                            // next exit, and the next one starts with what asked for attention.
                            int quiet = c.JzRel32Placeholder();
                            c.MovMem64(X86BlockEmitter.FrameBase, ChainCycleLimitRsp, X86BlockEmitter.ChainCountReg);
                            c.PatchRel32(quiet, c.Position);
                        }
                        X86BlockEmitter.EmitRetireCount(c, p, -pending);
                        c.PatchRel32(c.JmpRel32Placeholder(), resumeAt < 0 ? end : resumeAt);
                        if (stop >= 0)
                        {
                            c.PatchRel32(stop, c.Position);
                            X86BlockEmitter.EmitRetireCount(c, p, 1);
                            X86BlockEmitter.EmitContinuation(c, p, continuation, continuation == ContinueIndex ? target : index + 1);
                        }
                        foreach (int fault in faults) c.PatchRel32(fault, c.Position);
                        if (faults.Count == 0) return;
                        c.MovReg32Imm32(R8, index);
                        c.MovReg32Imm32(R9, branch);
                        c.JmpAbsoluteRel32(_chainExceptionPtr);
                    });
                }

                // EDX = GBR + R0.
                private static void EmitGbrAddress(X64Emitter x)
                {
                    x.Mov32(RDX, Bank, Off(GBR));
                    x.Add32(RDX, Bank, Off(R0));
                }

                // AND.B, OR.B, XOR.B #imm,@(R0,GBR): opcode digit 4, 1, 6 of the host's group 1.
                private static void EmitMemoryLogic(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op, byte group)
                {
                    byte imm = (byte)op.Reg0;
                    GprCache.Clear(p);
                    EmitGbrAddress(x);
                    int[] rare = { EmitLookup(x, true, 0) };
                    x.AluMem8Imm8BaseIndex(group, R11, RDX, imm);
                    EmitComposite(x, p, rare, (c, call) =>
                    {
                        EmitGbrAddress(c);
                        call(_chainHwLoad[0]);
                        EmitGbrAddress(c);
                        c.Movzx32FromMem8(RAX, X64RegPlan.RunState, RunStateIoValueOffset);
                        if (group == 4) c.And32Imm(RAX, imm); else if (group == 1) c.Or32Imm(RAX, imm); else c.Xor32Imm(RAX, imm);
                        call(_chainHwStore[0]);
                    });
                }

                public static void Emitx86_AND_B(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) => EmitMemoryLogic(x, p, ref op, 4);
                public static void Emitx86_OR_B(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) => EmitMemoryLogic(x, p, ref op, 1);
                public static void Emitx86_XOR_B(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) => EmitMemoryLogic(x, p, ref op, 6);

                public static void Emitx86_TST_B(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    byte imm = (byte)op.Reg0;
                    GprCache.Clear(p);
                    EmitGbrAddress(x);
                    int[] rare = { EmitLookup(x, false, 0) };
                    x.TestMem8Imm8BaseIndex(R11, RDX, 0, imm);
                    x.SetccReg8(0x94, T);
                    EmitComposite(x, p, rare, (c, call) =>
                    {
                        call(_chainHwLoad[0]);
                        c.TestMem8Imm8(X64RegPlan.RunState, RunStateIoValueOffset, imm);
                        c.SetccReg8(0x94, T);
                    });
                }

                // T = the byte was zero; its top bit is set.
                public static void Emitx86_TAS_B(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    int n = (int)op.Reg0;
                    GprCache.Read32(x, p, RDX, n);
                    GprCache.Clear(p);
                    int[] rare = { EmitLookup(x, true, 0) };
                    x.Movzx32FromMem8BaseIndex(RAX, R11, RDX);
                    x.AluMem8Imm8BaseIndex(1, R11, RDX, 0x80);
                    x.Test32RegReg(RAX, RAX);
                    x.SetccReg8(0x94, T);
                    EmitComposite(x, p, rare, (c, call) =>
                    {
                        call(_chainHwLoad[0]);
                        c.Movzx32FromMem8(RAX, X64RegPlan.RunState, RunStateIoValueOffset);
                        c.MovMem32(X86BlockEmitter.FrameBase, ChainOperandScratchRsp, RAX);
                        c.Or32Imm(RAX, 0x80);
                        c.Mov32(RDX, Bank, Off(n));
                        call(_chainHwStore[0]);
                        c.CmpMem32Imm8(X86BlockEmitter.FrameBase, ChainOperandScratchRsp, 0);
                        c.SetccReg8(0x94, T);
                    });
                }

                // MAC.L, MAC.W @Rm+,@Rn+: Rm's operand is read first; with Rm = Rn the second
                // follows it.
                private static void EmitMultiplyAccumulate(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op, bool isLong)
                {
                    int m = (int)op.Reg0, n = (int)op.Reg1, size = isLong ? 4 : 2, width = isLong ? 2 : 1;
                    GprCache.Clear(p);
                    int[] rare = new int[2];
                    x.Mov32(RDX, Bank, Off(m));
                    rare[0] = EmitLookup(x, false, width);
                    if (isLong) x.Movsxd64FromMem32BaseIndex(R8, R11, RDX); else x.Movsx64FromMem16BaseIndex(R8, R11, RDX);
                    x.Mov32(RDX, Bank, Off(n));
                    if (m == n) x.Add32Imm(RDX, size);
                    rare[1] = EmitLookup(x, false, width);
                    if (isLong) x.Movsxd64FromMem32BaseIndex(RAX, R11, RDX); else x.Movsx64FromMem16BaseIndex(RAX, R11, RDX);
                    int operands = x.Position;
                    x.AddMem32Imm32(Bank, Off(m), size);
                    x.AddMem32Imm32(Bank, Off(n), size);
                    x.Imul64RegReg(RAX, R8);
                    x.TestMem8Imm8(Bank, Off(SR), 2);
                    int saturate = x.JnzRel32Placeholder();
                    // MACH is the lower bank word.
                    x.Mov64(RCX, Bank, Off(MACH));
                    x.Rol64Imm(RCX, 32);
                    x.Add64RegReg(RAX, RCX);
                    x.Rol64Imm(RAX, 32);
                    x.MovMem64(Bank, Off(MACH), RAX);
                    int done = x.Position;
                    x.AddColdPath(saturate, c =>
                    {
                        if (isLong)
                        {
                            // 48-bit accumulator, sign-extended from MACH bit 15.
                            c.Movsx64FromMem16(RCX, Bank, Off(MACH));
                            c.Shl64Imm(RCX, 32);
                            c.Mov32(RDX, Bank, Off(MACL));
                            c.Or64RegReg(RCX, RDX);
                            c.Add64RegReg(RAX, RCX);
                            c.MovReg64Imm64(RCX, (1L << 47) - 1);
                            c.Cmp64RegReg(RAX, RCX);
                            c.Cmovg64RegReg(RAX, RCX);
                            c.MovReg64Imm64(RCX, -(1L << 47));
                            c.Cmp64RegReg(RAX, RCX);
                            c.Cmovl64RegReg(RAX, RCX);
                            c.Rol64Imm(RAX, 32);
                            c.MovMem64(Bank, Off(MACH), RAX);
                        }
                        else
                        {
                            // MACL alone, saturated to 32 bits.
                            c.Movsxd64FromMem32(RCX, Bank, Off(MACL));
                            c.Add64RegReg(RAX, RCX);
                            c.MovReg64Imm64(RCX, int.MaxValue);
                            c.Cmp64RegReg(RAX, RCX);
                            c.Cmovg64RegReg(RAX, RCX);
                            c.MovReg64Imm64(RCX, int.MinValue);
                            c.Cmp64RegReg(RAX, RCX);
                            c.Cmovl64RegReg(RAX, RCX);
                            c.MovMem32(Bank, Off(MACL), RAX);
                        }
                        c.PatchRel32(c.JmpRel32Placeholder(), done);
                    });
                    EmitComposite(x, p, rare, (c, call) =>
                    {
                        c.Mov32(RDX, Bank, Off(m));
                        call(_chainHwLoad[width]);
                        c.Mov32(RAX, X64RegPlan.RunState, RunStateIoValueOffset);
                        c.MovMem32(X86BlockEmitter.FrameBase, ChainOperandScratchRsp, RAX);
                        c.Mov32(RDX, Bank, Off(n));
                        if (m == n) c.Add32Imm(RDX, size);
                        call(_chainHwLoad[width]);
                        if (isLong)
                        {
                            c.Movsxd64FromMem32(R8, X86BlockEmitter.FrameBase, ChainOperandScratchRsp);
                            c.Movsxd64FromMem32(RAX, X64RegPlan.RunState, RunStateIoValueOffset);
                        }
                        else
                        {
                            c.Movsx64FromMem16(R8, X86BlockEmitter.FrameBase, ChainOperandScratchRsp);
                            c.Movsx64FromMem16(RAX, X64RegPlan.RunState, RunStateIoValueOffset);
                        }
                    }, operands);
                }

                public static void Emitx86_MAC_L(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) => EmitMultiplyAccumulate(x, p, ref op, true);
                public static void Emitx86_MAC_W(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) => EmitMultiplyAccumulate(x, p, ref op, false);

                // RAX = a store's data, from the bank.
                private static void EmitStoreData(X64Emitter x, ref MemoryAccess m)
                {
                    if (m.Data == SR) Control.EmitReadSR(x, RAX);
                    else if (m.Bits == 64) x.Mov64(RAX, Bank, Off(m.Data));
                    else x.Mov32(RAX, Bank, Off(m.Data));
                }

                // A store-queue prefetch sends the queue; any other moves no data software sees.
                public static void Emitx86_PREF(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    GprCache.Read32(x, p, RDX, (int)op.Reg0);
                    x.MovReg32Reg32(RAX, RDX);
                    x.Shr32Imm(RAX, 26);
                    x.Cmp32Imm(RAX, 0x38);
                    x.AddDeferredMemoryPath(new X64Emitter.DeferredMemoryPath
                    {
                        Kind = 2, Entry = x.JzRel32Placeholder(), OpIndex = p.CurrentInstructionIndex,
                        Mode = p.CurrentMode, PendingCount = p.PendingCountCycles, BranchIndex = p.DelaySlotBranchIndex,
                        Continuation = p.Continuation, ContinuationIndex = p.ContinuationIndex
                    });
                }

                // The rare paths, after the block body. EDX is still the address.
                internal static void EmitDeferredMemoryPaths(X64Emitter x, X64RegPlan p)
                {
                    for (int i = 0; i < x.DeferredMemoryPathCount; i++)
                    {
                        X64Emitter.DeferredMemoryPath d = x.DeferredMemoryPaths[i];
                        x.PatchRel32(d.Entry, x.Position);
                        if (d.Entry1 != 0) x.PatchRel32(d.Entry1, x.Position);
                        X86BlockEmitter.EmitRetireCount(x, p, d.PendingCount);
                        // A device may ask for the PC.
                        x.MovMem32Imm32(X64RegPlan.RunState, RunStateGlobalIndexOffset, d.OpIndex);

                        MemoryAccess m = default;
                        if (d.Kind == 2) x.CallAbsoluteRel32(_chainFlushStoreQueue);
                        else
                        {
                            if (!DecodeMemory(ref _icache[d.OpIndex], d.Mode, out m)) m = LiteralAccess(ref _icache[d.OpIndex]);
                            if (d.ReusedBase)
                            {
                                x.Mov32(RDX, Bank, Off(m.Base));
                                int displacement = m.Displacement + (m.Store ? m.Adjust : 0);
                                if (displacement != 0) x.Add32Imm(RDX, displacement);
                            }
                            int width = m.Bits == 8 ? 0 : m.Bits == 16 ? 1 : m.Bits == 32 ? 2 : 3;
                            if (m.Store)
                            {
                                EmitStoreData(x, ref m);
                                x.CallAbsoluteRel32(_chainHwStore[width]);
                            }
                            else
                                x.CallAbsoluteRel32(_chainHwLoad[width]);
                        }
                        x.Test32RegReg(RAX, RAX);
                        int fault = x.JlRel32Placeholder();

                        // What the op owes, through the bank.
                        if (d.Kind == 1 && !m.Store)
                        {
                            switch (m.Bits)
                            {
                                case 8: x.Movsx32FromMem8(RAX, X64RegPlan.RunState, RunStateIoValueOffset); break;
                                case 16: x.Movsx32FromMem16(RAX, X64RegPlan.RunState, RunStateIoValueOffset); break;
                                case 32: x.Mov32(RAX, X64RegPlan.RunState, RunStateIoValueOffset); break;
                                default: x.Mov64(RAX, X64RegPlan.RunState, RunStateIoValueOffset); break;
                            }
                            if (m.Bits == 64) x.MovMem64(Bank, Off(m.Data), RAX);
                            else x.MovMem32(Bank, Off(m.Data), RAX);
                        }
                        if (m.Adjust != 0) x.AddMem32Imm32(Bank, Off(m.Base), m.Adjust);

                        // An interrupt the core accepts now, or state the chain cannot continue in:
                        // leave right after this instruction, as the interpreter would notice it.
                        x.CmpMem16Imm8(X64RegPlan.RunState, RunStatePendingInterruptOffset, 0);
                        int stop = x.JnzRel32Placeholder();
                        for (int h = 0; h < GprCache.Hosts.Length; h++)
                        {
                            int guest = h == 0 ? d.Guest0 : d.Guest1;
                            if (guest >= 0) x.Mov32(GprCache.Hosts[h], Bank, Off(guest));
                        }
                        if (d.HostBase >= 0) x.Mov64(R11, X86BlockEmitter.FrameBase, LocalResolvedMemRsp + d.HostBase * 8);
                        X86BlockEmitter.EmitRetireCount(x, p, -d.PendingCount);
                        x.PatchRel32(x.JmpRel32Placeholder(), d.Resume);

                        x.PatchRel32(stop, x.Position);
                        X86BlockEmitter.EmitRetireCount(x, p, 1);
                        X86BlockEmitter.EmitContinuation(x, p, d.Continuation,
                            d.Continuation == ContinueIndex ? d.ContinuationIndex : d.OpIndex + 1);

                        // EAX = the error: the exception names this instruction and its branch.
                        x.PatchRel32(fault, x.Position);
                        x.MovReg32Imm32(R8, d.OpIndex);
                        x.MovReg32Imm32(R9, d.BranchIndex);
                        x.JmpAbsoluteRel32(_chainExceptionPtr);
                    }
                    x.DeferredMemoryPathCount = 0;
                }
            }
        }
    }
}
