#nullable disable
using ISA = PX86.SH4;
using static global::PX86.SEGADreamcastEmulator.SH4.SH4;

namespace PX86.SEGADreamcastEmulator.SH4
{
    public static unsafe partial class JITx86
    {
        public static partial class Instructions
        {
            // The FPU. The chain runs under the guest's rounding and denormal modes (MXCSR from
            // FPSCR.RM/DN), so scalar results come straight from the host instruction; only the
            // SH4's NaN pattern is put in on a path of its own. FPSCR.PR and SZ are compile-time
            // (RuntimeState.Mode).
            //
            // FIPR, FTRV and FSRRA accumulate in double under round-to-nearest, as the
            // interpreter does, and only the final conversion uses the guest's mode.
            public static class FPU
            {
                private const X64Reg RAX = X64Reg.RAX, RCX = X64Reg.RCX, R11 = X64Reg.R11;
                private const X64Reg Bank = X64RegPlan.Bank;
                private const byte Single = 0xF3, Double = 0xF2, PackedDouble = 0x66, Packed = 0;
                private const byte OpAdd = 0x58, OpMul = 0x59, OpSub = 0x5C, OpDiv = 0x5E, OpSqrt = 0x51, OpMovLoad = 0x10, OpMovStore = 0x11;
                private const byte OpCvtDoubleSingle = 0x5A, OpUcomi = 0x2E, OpCvtFromInt = 0x2A;

                private static int Fr(uint n) => (FR0 + (int)n) * 4;
                private static int Xf(uint n) => (XF0 + (int)n) * 4;
                private static bool IsDouble(X64RegPlan p) => (p.CurrentMode & ModePR) != 0;

                // A double is held with its high word in the even register.
                private static void LoadDouble(X64Emitter x, byte xmm, uint n)
                {
                    x.Mov64(RAX, Bank, Fr(n & 0xE));
                    x.Rol64Imm(RAX, 32);
                    x.MovqXmmFromReg64(xmm, RAX);
                }

                // Stores a single result, replacing any NaN with the SH4's.
                private static void StoreSingle(X64Emitter x, byte xmm, int offset)
                {
                    x.Ucomiss(xmm, xmm);
                    int nan = x.JpRel32Placeholder();
                    x.SseMem(Single, OpMovStore, xmm, Bank, offset);
                    int resume = x.Position;
                    x.AddColdPath(nan, c =>
                    {
                        c.MovMem32Imm32(Bank, offset, 0x7FBFFFFF);
                        c.PatchRel32(c.JmpRel32Placeholder(), resume);
                    });
                }

                private static void StoreDouble(X64Emitter x, byte xmm, uint n)
                {
                    int offset = Fr(n & 0xE);
                    x.Ucomisd(xmm, xmm);
                    int nan = x.JpRel32Placeholder();
                    x.MovqReg64FromXmm(RAX, xmm);
                    x.Rol64Imm(RAX, 32);
                    x.MovMem64(Bank, offset, RAX);
                    int resume = x.Position;
                    x.AddColdPath(nan, c =>
                    {
                        c.MovMem32Imm32(Bank, offset, 0x7FF7FFFF);
                        c.MovMem32Imm32(Bank, offset + 4, -1);
                        c.PatchRel32(c.JmpRel32Placeholder(), resume);
                    });
                }

                //================================================================ Arithmetic
                private static void EmitArithmetic(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op, byte opcode)
                {
                    if (!IsDouble(p))
                    {
                        x.SseMem(Single, OpMovLoad, 0, Bank, Fr(op.Reg1));
                        x.SseMem(Single, opcode, 0, Bank, Fr(op.Reg0));
                        StoreSingle(x, 0, Fr(op.Reg1));
                        return;
                    }
                    LoadDouble(x, 0, op.Reg1);
                    LoadDouble(x, 1, op.Reg0);
                    x.SseReg(Double, opcode, 0, 1);
                    StoreDouble(x, 0, op.Reg1);
                }

                public static void Emitx86_FADD(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) => EmitArithmetic(x, p, ref op, OpAdd);
                public static void Emitx86_FSUB(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) => EmitArithmetic(x, p, ref op, OpSub);
                public static void Emitx86_FMUL(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) => EmitArithmetic(x, p, ref op, OpMul);
                public static void Emitx86_FDIV(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) => EmitArithmetic(x, p, ref op, OpDiv);

                public static void Emitx86_FSQRT(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    if (!IsDouble(p))
                    {
                        x.SseMem(Single, OpSqrt, 0, Bank, Fr(op.Reg0));
                        StoreSingle(x, 0, Fr(op.Reg0));
                        return;
                    }
                    LoadDouble(x, 0, op.Reg0);
                    x.SseReg(Double, OpSqrt, 0, 0);
                    StoreDouble(x, 0, op.Reg0);
                }

                // FRn += FR0 * FRm, rounded once.
                public static void Emitx86_FMAC(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    if (!System.Runtime.Intrinsics.X86.Fma.IsSupported)
                    {
                        // The product is exact in double, and truncating twice is truncating once.
                        x.SseMem(Single, OpCvtDoubleSingle, 0, Bank, Fr(0));
                        x.SseMem(Single, OpCvtDoubleSingle, 1, Bank, Fr(op.Reg0));
                        x.SseReg(Double, OpMul, 0, 1);
                        x.SseMem(Single, OpCvtDoubleSingle, 1, Bank, Fr(op.Reg1));
                        x.SseReg(Double, OpAdd, 0, 1);
                        x.SseReg(Double, OpCvtDoubleSingle, 0, 0);
                        StoreSingle(x, 0, Fr(op.Reg1));
                        return;
                    }
                    x.SseMem(Single, OpMovLoad, 0, Bank, Fr(op.Reg1));
                    x.SseMem(Single, OpMovLoad, 1, Bank, Fr(0));
                    x.Vfmadd231ssMem(0, 1, Bank, Fr(op.Reg0));
                    StoreSingle(x, 0, Fr(op.Reg1));
                }

                public static void Emitx86_FABS(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) =>
                    x.AndMem32Imm32(Bank, Fr(IsDouble(p) ? op.Reg0 & 0xE : op.Reg0), 0x7FFFFFFF);

                public static void Emitx86_FNEG(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) =>
                    x.XorMem32Imm32(Bank, Fr(IsDouble(p) ? op.Reg0 & 0xE : op.Reg0), int.MinValue);

                private static void EmitCompareOperands(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    if (!IsDouble(p))
                    {
                        x.SseMem(Single, OpMovLoad, 0, Bank, Fr(op.Reg1));
                        x.SseMem(Packed, OpUcomi, 0, Bank, Fr(op.Reg0));
                        return;
                    }
                    LoadDouble(x, 0, op.Reg1);
                    LoadDouble(x, 1, op.Reg0);
                    x.Ucomisd(0, 1);
                }

                public static void Emitx86_FCMP_EQ(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    EmitCompareOperands(x, p, ref op);
                    x.SetccReg8(0x9B, RAX);                       // ordered
                    x.SetccReg8(0x94, X64RegPlan.TFlag);          // equal (or unordered)
                    x.Movzx32FromReg8(RAX, RAX);
                    x.And32RegReg(X64RegPlan.TFlag, RAX);
                }

                // Above is false for unordered operands.
                public static void Emitx86_FCMP_GT(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    EmitCompareOperands(x, p, ref op);
                    SH4.SetT(x, p, SH4.CcA);
                }

                //================================================================ Conversion
                public static void Emitx86_FLOAT(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    x.PxorXmm(0, 0);
                    if (!IsDouble(p))
                    {
                        x.SseMem(Single, OpCvtFromInt, 0, Bank, X64RegPlan.RegOffset(FPUL));
                        x.SseMem(Single, OpMovStore, 0, Bank, Fr(op.Reg0));
                        return;
                    }
                    x.SseMem(Double, OpCvtFromInt, 0, Bank, X64RegPlan.RegOffset(FPUL));
                    x.MovqReg64FromXmm(RAX, 0);
                    x.Rol64Imm(RAX, 32);
                    x.MovMem64(Bank, Fr(op.Reg0 & 0xE), RAX);
                }

                // The host's out-of-range result is 0x80000000, right for NaN and the negative
                // side; a positive overflow saturates.
                public static void Emitx86_FTRC(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    bool isDouble = IsDouble(p);
                    if (isDouble)
                    {
                        LoadDouble(x, 0, op.Reg0);
                        x.Cvttsd2siReg32(RAX, 0);
                    }
                    else
                    {
                        x.SseMem(Single, OpMovLoad, 0, Bank, Fr(op.Reg0));
                        x.Cvttss2siReg32FromXmm(RAX, 0);
                    }
                    x.Cmp32Imm(RAX, int.MinValue);
                    int edge = x.JzRel32Placeholder();
                    int resume = x.Position;
                    x.MovMem32(Bank, X64RegPlan.RegOffset(FPUL), RAX);
                    x.AddColdPath(edge, c =>
                    {
                        c.PxorXmm(1, 1);
                        if (isDouble) c.Ucomisd(0, 1); else c.Ucomiss(0, 1);
                        c.PatchRel32(c.JbeRel32Placeholder(), resume);
                        c.MovReg32Imm32(RAX, int.MaxValue);
                        c.PatchRel32(c.JmpRel32Placeholder(), resume);
                    });
                }

                public static void Emitx86_FCNVSD(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    x.PxorXmm(0, 0);
                    x.SseMem(Single, OpCvtDoubleSingle, 0, Bank, X64RegPlan.RegOffset(FPUL));
                    StoreDouble(x, 0, op.Reg0 * 2);
                }

                public static void Emitx86_FCNVDS(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    LoadDouble(x, 0, op.Reg0 * 2);
                    x.SseReg(Double, OpCvtDoubleSingle, 0, 0);
                    StoreSingle(x, 0, X64RegPlan.RegOffset(FPUL));
                }

                //================================================================ Vector / approximation
                private static void EmitHostRounding(X64Emitter x) => x.Ldmxcsr(X86BlockEmitter.FrameBase, ChainNearestMxcsrRsp);
                private static void EmitGuestRounding(X64Emitter x) => x.Ldmxcsr(X64RegPlan.RunState, RunStateMxcsrOffset);

                public static void Emitx86_FIPR(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    uint m = op.Reg0 * 4, n = op.Reg1 * 4;
                    // The products of two singles are exact in double.
                    for (uint half = 0; half < 4; half += 2)
                    {
                        byte a = (byte)(half == 0 ? 0 : 2);
                        x.SseMem(Packed, OpCvtDoubleSingle, a, Bank, Fr(m + half));
                        x.SseMem(Packed, OpCvtDoubleSingle, 1, Bank, Fr(n + half));
                        x.SseReg(PackedDouble, OpMul, a, 1);
                    }
                    EmitHostRounding(x);
                    x.PxorXmm(3, 3);
                    x.SseReg(Double, OpAdd, 3, 0);
                    x.SseReg(PackedDouble, 0x15, 0, 0);             // unpckhpd: product 1
                    x.SseReg(Double, OpAdd, 3, 0);
                    x.SseReg(Double, OpAdd, 3, 2);
                    x.SseReg(PackedDouble, 0x15, 2, 2);
                    x.SseReg(Double, OpAdd, 3, 2);
                    EmitGuestRounding(x);
                    x.SseReg(Double, OpCvtDoubleSingle, 3, 3);
                    StoreSingle(x, 3, Fr(n + 3));
                }

                public static void Emitx86_FTRV(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    uint n = op.Reg0 * 4;
                    // XMM0..3 = each vector element twice; the matrix is read without DAZ.
                    x.SseMem(Packed, OpCvtDoubleSingle, 0, Bank, Fr(n));
                    x.SseMem(Packed, OpCvtDoubleSingle, 2, Bank, Fr(n + 2));
                    x.MovdquReg(1, 0);
                    x.SseReg(PackedDouble, 0x14, 0, 0);             // unpcklpd
                    x.SseReg(PackedDouble, 0x15, 1, 1);             // unpckhpd
                    x.MovdquReg(3, 2);
                    x.SseReg(PackedDouble, 0x14, 2, 2);
                    x.SseReg(PackedDouble, 0x15, 3, 3);
                    EmitHostRounding(x);
                    for (uint half = 0; half < 4; half += 2)
                    {
                        for (uint column = 0; column < 4; column++)
                        {
                            byte t = column == 0 ? (byte)4 : (byte)5;
                            x.SseMem(Packed, OpCvtDoubleSingle, t, Bank, Xf(column * 4 + half));
                            x.SseReg(PackedDouble, OpMul, t, (byte)column);
                            if (column != 0) x.SseReg(PackedDouble, OpAdd, 4, 5);
                        }
                        if (half == 0) x.MovdquStore(X86BlockEmitter.FrameBase, ChainVectorScratchRsp, 4);
                    }
                    EmitGuestRounding(x);
                    x.SseReg(PackedDouble, OpCvtDoubleSingle, 5, 4);
                    x.SseMem(PackedDouble, OpMovLoad, 4, X86BlockEmitter.FrameBase, ChainVectorScratchRsp);
                    x.SseReg(PackedDouble, OpCvtDoubleSingle, 4, 4);
                    x.Punpcklqdq(4, 5);
                    x.MovdquReg(5, 4);
                    x.Cmpps(5, 5, 3);                               // unordered lanes
                    x.Movmskps(RAX, 5);
                    x.Test32RegReg(RAX, RAX);
                    int nan = x.JnzRel32Placeholder();
                    int resume = x.Position;
                    x.MovdquStore(Bank, Fr(n), 4);
                    x.AddColdPath(nan, c =>
                    {
                        c.MovReg32Imm32(RAX, 0x7FBFFFFF);
                        c.MovdXmmFromReg32(0, RAX);
                        c.Pshufd(0, 0, 0);
                        c.PandXmm(0, 5);
                        c.PandnXmm(5, 4);
                        c.PorXmm(5, 0);
                        c.MovdquReg(4, 5);
                        c.PatchRel32(c.JmpRel32Placeholder(), resume);
                    });
                }

                public static void Emitx86_FSCA(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    x.Movzx32FromMem16(RAX, Bank, X64RegPlan.RegOffset(FPUL));
                    x.Mov64BaseIndexScale8Disp32(RAX, X86BlockEmitter.ChainTlbMapReg, RAX, (FastLoadEntries + FastStoreEntries) * 8);
                    x.MovMem64(Bank, Fr(op.Reg0 * 2), RAX);
                }

                public static void Emitx86_FSRRA(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    x.PxorXmm(0, 0);
                    x.SseMem(Single, OpCvtDoubleSingle, 0, Bank, Fr(op.Reg0));
                    EmitHostRounding(x);
                    x.SseReg(Double, OpSqrt, 0, 0);
                    x.SseMem(Double, OpMovLoad, 1, X86BlockEmitter.FrameBase, ChainDoubleOneRsp);
                    x.SseReg(Double, OpDiv, 1, 0);
                    x.SseReg(Double, OpCvtDoubleSingle, 1, 1);
                    EmitGuestRounding(x);
                    StoreSingle(x, 1, Fr(op.Reg0));
                }

                //================================================================ Constants / moves
                public static void Emitx86_FLDI0(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) => x.MovMem32Imm32(Bank, Fr(op.Reg0), 0);
                public static void Emitx86_FLDI1(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op) => x.MovMem32Imm32(Bank, Fr(op.Reg0), 0x3F800000);

                public static void Emitx86_FLDS(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    x.Mov32(RAX, Bank, Fr(op.Reg0));
                    x.MovMem32(Bank, X64RegPlan.RegOffset(FPUL), RAX);
                }

                public static void Emitx86_FSTS(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    x.Mov32(RAX, Bank, X64RegPlan.RegOffset(FPUL));
                    x.MovMem32(Bank, Fr(op.Reg0), RAX);
                }

                // SZ=1 operands name register pairs: even = DRn (FR pair), odd = XDn (XF pair).
                public static void Emitx86_FMOV(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    if ((p.CurrentMode & ModeSZ) == 0)
                    {
                        x.Mov32(RAX, Bank, Fr(op.Reg0));
                        x.MovMem32(Bank, Fr(op.Reg1), RAX);
                        return;
                    }
                    x.Mov64(RAX, Bank, (op.Reg0 & 1) == 0 ? Fr(op.Reg0) : Xf(op.Reg0 & 0xE));
                    x.MovMem64(Bank, (op.Reg1 & 1) == 0 ? Fr(op.Reg1) : Xf(op.Reg1 & 0xE), RAX);
                }

                // The other register bank becomes the active one: FR0-15 and XF0-15 trade places.
                public static void Emitx86_FRCHG(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    Control.EmitSwapFloatBanks(x);
                    x.XorMem32Imm32(Bank, X64RegPlan.RegOffset(FPSCR), (int)FPSCR_FR);
                }

                // The block goes on in the other transfer size (the scanner tracks the mode).
                public static void Emitx86_FSCHG(X64Emitter x, X64RegPlan p, ref ISA.ICacheEntry op)
                {
                    x.XorMem32Imm32(Bank, X64RegPlan.RegOffset(FPSCR), (int)FPSCR_SZ);
                    x.XorMem32Imm32(X64RegPlan.RunState, RunStateModeOffset, (int)ModeSZ);
                }
            }
        }
    }
}
