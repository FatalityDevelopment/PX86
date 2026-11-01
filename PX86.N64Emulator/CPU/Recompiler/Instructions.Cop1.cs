using System;

namespace PX86.N64Emulator
{
    using OpIndexes = global::PX86.VR4300.OpIndexes;
    using ICacheEntry = global::PX86.VR4300.ICacheEntry;

    public static unsafe partial class JITx86_VR4300
    {
        // COP1, the interpreter's FPU (CPU/FPU.cs) in scalar SSE: IEEE single and double
        // in round-to-nearest (the interpreter's C# arithmetic), FCR31's condition bit
        // for the compares, its rounding mode only where the interpreter reads it
        // (CVT.W/CVT.L), and .NET's saturating float-to-integer conversions.
        //
        // Status.FR selects the register model: FR=1, 32 64-bit registers; FR=0, a single
        // in an odd register is the high word of the even one and a double is the even
        // pair. Only odd register numbers differ between the two, so an instruction that
        // names one is emitted for both models behind a test of RuntimeState.Fr.

        private const int FcrCondition = 0x00800000;

        private static int FprSingleDisp(int n, bool fr) =>
            FprDelta + (fr ? n * 8 : (n & ~1) * 8 + (n & 1) * 4);

        private static int FprDoubleDisp(int n, bool fr) =>
            FprDelta + (fr ? n : n & ~1) * 8;

        private static void EmitCop1Usable(X64Emitter x, X64RegPlan p)
        {
            x.CmpMem8Imm8(p.IsBranchingBase, RunStateCop1Usable, 0);
            AddException(x, p, x.JeRel32Placeholder(), CPU.CoprocessorUnusable, 1);
        }

        // body(fr) once when no register named is odd, else for each model.
        private static void EmitForModels(X64Emitter x, X64RegPlan p, bool anyOdd, Action<bool> body)
        {
            if (!anyOdd)
            {
                body(true);
                return;
            }
            x.CmpMem8Imm8(p.IsBranchingBase, RunStateFr, 0);
            int fr0 = x.JeRel32Placeholder();
            body(true);
            int done = x.JmpRel32Placeholder();
            x.PatchRel32(fr0, x.Position);
            body(false);
            x.PatchRel32(done, x.Position);
        }

        private static bool Odd(int a, int b = 0, int c = 0) => ((a | b | c) & 1) != 0;

        // A GPR <-> FPR move of the word or doubleword in `reg`.
        private static void EmitLoadFpr(X64Emitter x, X64RegPlan p, int n, bool wide, X64Reg dst)
        {
            EmitForModels(x, p, Odd(n), fr =>
            {
                if (wide) x.Mov64(dst, p.GPrBase, FprDoubleDisp(n, fr));
                else x.Mov32(dst, p.GPrBase, FprSingleDisp(n, fr));
            });
        }

        private static void EmitStoreFpr(X64Emitter x, X64RegPlan p, int n, bool wide, X64Reg src)
        {
            EmitForModels(x, p, Odd(n), fr =>
            {
                if (wide) x.MovMem64(p.GPrBase, FprDoubleDisp(n, fr), src);
                else x.MovMem32(p.GPrBase, FprSingleDisp(n, fr), src);
            });
        }

        // XMM loads/stores of an FPR (movd/movq).
        private static void LoadXmm(X64Emitter x, X64RegPlan p, byte xmm, int n, bool dbl, bool fr)
        {
            if (dbl) x.SseRegMem(0xF3, false, 0x7E, xmm, p.GPrBase, FprDoubleDisp(n, fr));
            else x.SseRegMem(0x66, false, 0x6E, xmm, p.GPrBase, FprSingleDisp(n, fr));
        }

        private static void StoreXmm(X64Emitter x, X64RegPlan p, byte xmm, int n, bool dbl, bool fr)
        {
            if (dbl) x.SseRegMem(0x66, false, 0xD6, xmm, p.GPrBase, FprDoubleDisp(n, fr));
            else x.SseRegMem(0x66, false, 0x7E, xmm, p.GPrBase, FprSingleDisp(n, fr));
        }

        private static void RegisterCop1(X86InstructionSet s)
        {
            s.Set(OpIndexes.ASM_MFC1, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) =>
            {
                EmitCop1Usable(x, p);
                EmitLoadFpr(x, p, op.Fs, false, X64Reg.RAX);
                StoreGprSext32(x, p, op.Rt, X64Reg.RAX);
            });
            s.Set(OpIndexes.ASM_DMFC1, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) =>
            {
                EmitCop1Usable(x, p);
                EmitLoadFpr(x, p, op.Fs, true, X64Reg.RAX);
                StoreGpr(x, p, op.Rt, X64Reg.RAX);
            });
            s.Set(OpIndexes.ASM_MTC1, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) =>
            {
                EmitCop1Usable(x, p);
                LoadGpr(x, p, op.Rt, X64Reg.RAX);
                EmitStoreFpr(x, p, op.Fs, false, X64Reg.RAX);
            });
            s.Set(OpIndexes.ASM_DMTC1, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) =>
            {
                EmitCop1Usable(x, p);
                LoadGpr(x, p, op.Rt, X64Reg.RAX);
                EmitStoreFpr(x, p, op.Fs, true, X64Reg.RAX);
            });
            s.Set(OpIndexes.ASM_CFC1, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) =>
            {
                EmitCop1Usable(x, p);
                if ((op.Rt & 31) == 0) return;
                if (op.Fs == 31)
                {
                    x.Movsxd64FromMem32(X64Reg.RAX, p.IsBranchingBase, RunStateFCR31);
                    StoreGpr(x, p, op.Rt, X64Reg.RAX);
                }
                else
                    x.MovMem64Imm32(p.GPrBase, X64RegPlan.GprOffset(op.Rt), op.Fs == 0 ? 0x00000511 : 0);
            });
            s.Set(OpIndexes.ASM_CTC1, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) =>
            {
                EmitCop1Usable(x, p);
                if (op.Fs != 31) return;
                LoadGpr(x, p, op.Rt, X64Reg.RAX);
                x.And32Imm(X64Reg.RAX, 0x0183ffff);
                x.MovMem32(p.IsBranchingBase, RunStateFCR31, X64Reg.RAX);
            });

            s.Set(OpIndexes.ASM_LWC1, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitCop1Usable(x, p); EmitLoad(x, p, ref op, 32, false, true); });
            s.Set(OpIndexes.ASM_LDC1, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitCop1Usable(x, p); EmitLoad(x, p, ref op, 64, false, true); });
            s.Set(OpIndexes.ASM_SWC1, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitCop1Usable(x, p); EmitStore(x, p, ref op, 32, true); });
            s.Set(OpIndexes.ASM_SDC1, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitCop1Usable(x, p); EmitStore(x, p, ref op, 64, true); });

            // Bitwise: ABS/NEG/MOV.
            RegisterBitwise(s, OpIndexes.ASM_ABS_S, false, 0);
            RegisterBitwise(s, OpIndexes.ASM_NEG_S, false, 1);
            RegisterBitwise(s, OpIndexes.ASM_MOV_S, false, 2);
            RegisterBitwise(s, OpIndexes.ASM_ABS_D, true, 0);
            RegisterBitwise(s, OpIndexes.ASM_NEG_D, true, 1);
            RegisterBitwise(s, OpIndexes.ASM_MOV_D, true, 2);

            // Arithmetic: addss/subss/mulss/divss (F3 0F 58/5C/59/5E), F2 for double.
            RegisterArithmetic(s, OpIndexes.ASM_ADD_S, false, 0x58);
            RegisterArithmetic(s, OpIndexes.ASM_SUB_S, false, 0x5C);
            RegisterArithmetic(s, OpIndexes.ASM_MUL_S, false, 0x59);
            RegisterArithmetic(s, OpIndexes.ASM_DIV_S, false, 0x5E);
            RegisterArithmetic(s, OpIndexes.ASM_ADD_D, true, 0x58);
            RegisterArithmetic(s, OpIndexes.ASM_SUB_D, true, 0x5C);
            RegisterArithmetic(s, OpIndexes.ASM_MUL_D, true, 0x59);
            RegisterArithmetic(s, OpIndexes.ASM_DIV_D, true, 0x5E);

            // SQRT.S is (float)Math.Sqrt((double)a); SQRT.D is Math.Sqrt.
            s.Set(OpIndexes.ASM_SQRT_S, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) =>
            {
                EmitCop1Usable(x, p);
                int fs = op.Fs, fd = op.Fd;
                EmitForModels(x, p, Odd(fs, fd), fr =>
                {
                    LoadXmm(x, p, 0, fs, false, fr);
                    x.SseRegReg(0xF3, false, 0x5A, 0, 0);   // cvtss2sd
                    x.SseRegReg(0xF2, false, 0x51, 0, 0);   // sqrtsd
                    x.SseRegReg(0xF2, false, 0x5A, 0, 0);   // cvtsd2ss
                    StoreXmm(x, p, 0, fd, false, fr);
                });
            });
            s.Set(OpIndexes.ASM_SQRT_D, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) =>
            {
                EmitCop1Usable(x, p);
                int fs = op.Fs, fd = op.Fd;
                EmitForModels(x, p, Odd(fs, fd), fr =>
                {
                    LoadXmm(x, p, 0, fs, true, fr);
                    x.SseRegReg(0xF2, false, 0x51, 0, 0);
                    StoreXmm(x, p, 0, fd, true, fr);
                });
            });

            // Compares: the low three bits of the condition select F, UN, EQ, UEQ, OLT,
            // ULT, OLE, ULE; the signaling eight are the same (no exceptions are raised).
            int[] compareS =
            {
                OpIndexes.ASM_C_F_S, OpIndexes.ASM_C_UN_S, OpIndexes.ASM_C_EQ_S, OpIndexes.ASM_C_UEQ_S,
                OpIndexes.ASM_C_OLT_S, OpIndexes.ASM_C_ULT_S, OpIndexes.ASM_C_OLE_S, OpIndexes.ASM_C_ULE_S,
                OpIndexes.ASM_C_SF_S, OpIndexes.ASM_C_NGLE_S, OpIndexes.ASM_C_SEQ_S, OpIndexes.ASM_C_NGL_S,
                OpIndexes.ASM_C_LT_S, OpIndexes.ASM_C_NGE_S, OpIndexes.ASM_C_LE_S, OpIndexes.ASM_C_NGT_S
            };
            int[] compareD =
            {
                OpIndexes.ASM_C_F_D, OpIndexes.ASM_C_UN_D, OpIndexes.ASM_C_EQ_D, OpIndexes.ASM_C_UEQ_D,
                OpIndexes.ASM_C_OLT_D, OpIndexes.ASM_C_ULT_D, OpIndexes.ASM_C_OLE_D, OpIndexes.ASM_C_ULE_D,
                OpIndexes.ASM_C_SF_D, OpIndexes.ASM_C_NGLE_D, OpIndexes.ASM_C_SEQ_D, OpIndexes.ASM_C_NGL_D,
                OpIndexes.ASM_C_LT_D, OpIndexes.ASM_C_NGE_D, OpIndexes.ASM_C_LE_D, OpIndexes.ASM_C_NGT_D
            };
            for (int c = 0; c < 16; c++)
            {
                RegisterCompare(s, compareS[c], false, c & 7);
                RegisterCompare(s, compareD[c], true, c & 7);
            }

            // Integer conversions: mode 0 = round-to-even, 1 = truncate, 2 = ceiling,
            // 3 = floor (roundsd immediates 0, 3, 2, 1); -1 = FCR31's mode.
            RegisterToInteger(s, OpIndexes.ASM_ROUND_W_S, false, false, 0);
            RegisterToInteger(s, OpIndexes.ASM_TRUNC_W_S, false, false, 1);
            RegisterToInteger(s, OpIndexes.ASM_CEIL_W_S, false, false, 2);
            RegisterToInteger(s, OpIndexes.ASM_FLOOR_W_S, false, false, 3);
            RegisterToInteger(s, OpIndexes.ASM_CVT_W_S, false, false, -1);
            RegisterToInteger(s, OpIndexes.ASM_ROUND_L_S, false, true, 0);
            RegisterToInteger(s, OpIndexes.ASM_TRUNC_L_S, false, true, 1);
            RegisterToInteger(s, OpIndexes.ASM_CEIL_L_S, false, true, 2);
            RegisterToInteger(s, OpIndexes.ASM_FLOOR_L_S, false, true, 3);
            RegisterToInteger(s, OpIndexes.ASM_CVT_L_S, false, true, -1);
            RegisterToInteger(s, OpIndexes.ASM_ROUND_W_D, true, false, 0);
            RegisterToInteger(s, OpIndexes.ASM_TRUNC_W_D, true, false, 1);
            RegisterToInteger(s, OpIndexes.ASM_CEIL_W_D, true, false, 2);
            RegisterToInteger(s, OpIndexes.ASM_FLOOR_W_D, true, false, 3);
            RegisterToInteger(s, OpIndexes.ASM_CVT_W_D, true, false, -1);
            RegisterToInteger(s, OpIndexes.ASM_ROUND_L_D, true, true, 0);
            RegisterToInteger(s, OpIndexes.ASM_TRUNC_L_D, true, true, 1);
            RegisterToInteger(s, OpIndexes.ASM_CEIL_L_D, true, true, 2);
            RegisterToInteger(s, OpIndexes.ASM_FLOOR_L_D, true, true, 3);
            RegisterToInteger(s, OpIndexes.ASM_CVT_L_D, true, true, -1);

            // Float <-> float and integer -> float.
            s.Set(OpIndexes.ASM_CVT_D_S, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) =>
                EmitConvert(x, p, op.Fs, op.Fd, false, true, xx => x.SseRegReg(0xF3, false, 0x5A, 0, 0)));
            s.Set(OpIndexes.ASM_CVT_S_D, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) =>
                EmitConvert(x, p, op.Fs, op.Fd, true, false, xx => x.SseRegReg(0xF2, false, 0x5A, 0, 0)));
            s.Set(OpIndexes.ASM_CVT_S_W, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) =>
                EmitFromInteger(x, p, op.Fs, op.Fd, false, false));
            s.Set(OpIndexes.ASM_CVT_D_W, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) =>
                EmitFromInteger(x, p, op.Fs, op.Fd, false, true));
            s.Set(OpIndexes.ASM_CVT_S_L, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) =>
                EmitFromInteger(x, p, op.Fs, op.Fd, true, false));
            s.Set(OpIndexes.ASM_CVT_D_L, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) =>
                EmitFromInteger(x, p, op.Fs, op.Fd, true, true));
        }

        private static void RegisterBitwise(X86InstructionSet s, int index, bool dbl, int kind)
        {
            s.Set(index, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) =>
            {
                EmitCop1Usable(x, p);
                int fs = op.Fs, fd = op.Fd;
                EmitForModels(x, p, Odd(fs, fd), fr =>
                {
                    if (dbl)
                    {
                        x.Mov64(X64Reg.RAX, p.GPrBase, FprDoubleDisp(fs, fr));
                        if (kind == 0) { x.Shl64Imm(X64Reg.RAX, 1); x.Shr64Imm(X64Reg.RAX, 1); }
                        else if (kind == 1) { x.MovReg64Imm64(X64Reg.RCX, long.MinValue); x.Xor64RegReg(X64Reg.RAX, X64Reg.RCX); }
                        x.MovMem64(p.GPrBase, FprDoubleDisp(fd, fr), X64Reg.RAX);
                    }
                    else
                    {
                        x.Mov32(X64Reg.RAX, p.GPrBase, FprSingleDisp(fs, fr));
                        if (kind == 0) x.And32Imm(X64Reg.RAX, 0x7fffffff);
                        else if (kind == 1) x.Xor32Imm(X64Reg.RAX, unchecked((int)0x80000000u));
                        x.MovMem32(p.GPrBase, FprSingleDisp(fd, fr), X64Reg.RAX);
                    }
                });
            });
        }

        private static void RegisterArithmetic(X86InstructionSet s, int index, bool dbl, byte opcode)
        {
            s.Set(index, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) =>
            {
                EmitCop1Usable(x, p);
                int fs = op.Fs, ft = op.Ft, fd = op.Fd;
                EmitForModels(x, p, Odd(fs, ft, fd), fr =>
                {
                    LoadXmm(x, p, 0, fs, dbl, fr);
                    LoadXmm(x, p, 1, ft, dbl, fr);
                    x.SseRegReg(dbl ? (byte)0xF2 : (byte)0xF3, false, opcode, 0, 1);
                    StoreXmm(x, p, 0, fd, dbl, fr);
                });
            });
        }

        // ucomis{s,d} sets ZF/PF/CF: unordered 1/1/1, less 0/0/1, equal 1/0/0, greater 0/0/0.
        private static void RegisterCompare(X86InstructionSet s, int index, bool dbl, int condition)
        {
            s.Set(index, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) =>
            {
                EmitCop1Usable(x, p);
                if (condition == 0)
                {
                    x.AndMem32Imm32(p.IsBranchingBase, RunStateFCR31, ~FcrCondition);
                    return;
                }
                int fs = op.Fs, ft = op.Ft;
                EmitForModels(x, p, Odd(fs, ft), fr =>
                {
                    // OLT/OLE compare (b, a) so an unordered pair leaves CF set and fails.
                    bool swap = condition == 4 || condition == 6;
                    LoadXmm(x, p, 0, swap ? ft : fs, dbl, fr);
                    LoadXmm(x, p, 1, swap ? fs : ft, dbl, fr);
                    x.SseRegReg(dbl ? (byte)0x66 : (byte)0, false, 0x2E, 0, 1);
                    switch (condition)
                    {
                        case 1: x.SetccReg8(0x9A, X64Reg.RAX); break;                 // UN: PF
                        case 2:                                                         // EQ: ZF && !PF
                            x.SetccReg8(0x94, X64Reg.RAX);
                            x.SetccReg8(0x9B, X64Reg.RCX);
                            x.And32RegReg(X64Reg.RAX, X64Reg.RCX);
                            break;
                        case 3: x.SetccReg8(0x94, X64Reg.RAX); break;                 // UEQ: ZF
                        case 4: x.SetccReg8(0x97, X64Reg.RAX); break;                 // OLT: b > a
                        case 5: x.SetccReg8(0x92, X64Reg.RAX); break;                 // ULT: CF
                        case 6: x.SetccReg8(0x93, X64Reg.RAX); break;                 // OLE: b >= a
                        default: x.SetccReg8(0x96, X64Reg.RAX); break;                // ULE: CF || ZF
                    }
                });
                x.Movzx32FromReg8(X64Reg.RAX, X64Reg.RAX);
                x.Shl32Imm(X64Reg.RAX, 23);
                x.Mov32(X64Reg.RCX, p.IsBranchingBase, RunStateFCR31);
                x.And32Imm(X64Reg.RCX, ~FcrCondition);
                x.Or32RegReg(X64Reg.RCX, X64Reg.RAX);
                x.MovMem32(p.IsBranchingBase, RunStateFCR31, X64Reg.RCX);
            });
        }

        // The value in XMM0 (a double) rounded by `mode` and converted as .NET converts:
        // NaN -> 0, out of range saturates. Result in RAX.
        private static void EmitDoubleToInteger(X64Emitter x, bool wide, int mode)
        {
            x.Roundsd(0, 0, mode switch { 1 => (byte)3, 2 => (byte)2, 3 => (byte)1, _ => (byte)0 });
            x.SseRegReg(0xF2, wide, 0x2C, (byte)X64Reg.RAX, 0);   // cvttsd2si
            if (wide)
            {
                x.MovReg64Imm64(X64Reg.RCX, long.MinValue);
                x.Cmp64RegReg(X64Reg.RAX, X64Reg.RCX);
            }
            else
                x.Cmp32Imm(X64Reg.RAX, int.MinValue);
            int exact = x.JnzRel32Placeholder();
            // The indefinite result: NaN, a positive overflow, or the true minimum.
            x.SseRegReg(0x66, false, 0x2E, 0, 0);                  // ucomisd xmm0, xmm0
            int notNaN = x.JnpRel32Placeholder();
            x.Xor32RegReg(X64Reg.RAX, X64Reg.RAX);
            int done0 = x.JmpRel32Placeholder();
            x.PatchRel32(notNaN, x.Position);
            x.SseRegReg(0x66, false, 0xEF, 1, 1);                  // pxor xmm1, xmm1
            x.SseRegReg(0x66, false, 0x2E, 0, 1);                  // ucomisd xmm0, xmm1
            int negative = x.JbeRel32Placeholder();
            if (wide) x.MovReg64Imm64(X64Reg.RAX, long.MaxValue);
            else x.MovReg32Imm32(X64Reg.RAX, int.MaxValue);
            x.PatchRel32(negative, x.Position);
            x.PatchRel32(done0, x.Position);
            x.PatchRel32(exact, x.Position);
        }

        private static void RegisterToInteger(X86InstructionSet s, int index, bool fromDouble, bool wide, int mode)
        {
            s.Set(index, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) =>
            {
                EmitCop1Usable(x, p);
                int fs = op.Fs, fd = op.Fd;
                EmitForModels(x, p, Odd(fs, fd), fr =>
                {
                    LoadXmm(x, p, 0, fs, fromDouble, fr);
                    if (!fromDouble)
                        x.SseRegReg(0xF3, false, 0x5A, 0, 0);          // (double)float
                    if (mode >= 0)
                        EmitDoubleToInteger(x, wide, mode);
                    else
                    {
                        // FCR31's rounding mode, read at run time.
                        x.Mov32(X64Reg.RCX, p.IsBranchingBase, RunStateFCR31);
                        x.And32Imm(X64Reg.RCX, 3);
                        x.Cmp32Imm(X64Reg.RCX, 1);
                        int truncate = x.JeRel32Placeholder();
                        x.Cmp32Imm(X64Reg.RCX, 2);
                        int ceiling = x.JeRel32Placeholder();
                        x.Cmp32Imm(X64Reg.RCX, 3);
                        int floor = x.JeRel32Placeholder();
                        EmitDoubleToInteger(x, wide, 0);
                        int done1 = x.JmpRel32Placeholder();
                        x.PatchRel32(truncate, x.Position);
                        EmitDoubleToInteger(x, wide, 1);
                        int done2 = x.JmpRel32Placeholder();
                        x.PatchRel32(ceiling, x.Position);
                        EmitDoubleToInteger(x, wide, 2);
                        int done3 = x.JmpRel32Placeholder();
                        x.PatchRel32(floor, x.Position);
                        EmitDoubleToInteger(x, wide, 3);
                        x.PatchRel32(done1, x.Position);
                        x.PatchRel32(done2, x.Position);
                        x.PatchRel32(done3, x.Position);
                    }
                    if (wide) x.MovMem64(p.GPrBase, FprDoubleDisp(fd, fr), X64Reg.RAX);
                    else x.MovMem32(p.GPrBase, FprSingleDisp(fd, fr), X64Reg.RAX);
                });
            });
        }

        private static void EmitConvert(X64Emitter x, X64RegPlan p, int fs, int fd, bool fromDouble, bool toDouble, Action<int> convert)
        {
            EmitCop1Usable(x, p);
            EmitForModels(x, p, Odd(fs, fd), fr =>
            {
                LoadXmm(x, p, 0, fs, fromDouble, fr);
                convert(0);
                StoreXmm(x, p, 0, fd, toDouble, fr);
            });
        }

        // CVT.S/D.W/L: (float)(int), (double)(int), (float)(long), (double)(long).
        private static void EmitFromInteger(X64Emitter x, X64RegPlan p, int fs, int fd, bool fromLong, bool toDouble)
        {
            EmitCop1Usable(x, p);
            EmitForModels(x, p, Odd(fs, fd), fr =>
            {
                if (fromLong) x.Mov64(X64Reg.RAX, p.GPrBase, FprDoubleDisp(fs, fr));
                else x.Mov32(X64Reg.RAX, p.GPrBase, FprSingleDisp(fs, fr));
                x.SseRegReg(0x66, false, 0xEF, 0, 0);                  // pxor xmm0, xmm0
                x.SseRegReg(toDouble ? (byte)0xF2 : (byte)0xF3, fromLong, 0x2A, 0, (byte)X64Reg.RAX);
                StoreXmm(x, p, 0, fd, toDouble, fr);
            });
        }

        // BC1F/BC1T(L): taken on FCR31's condition bit (23), after the usability test.
        private static int EmitCop1BranchCondition(X64Emitter x, X64RegPlan p, ref ICacheEntry op)
        {
            EmitCop1Usable(x, p);
            x.TestMem32Imm(p.IsBranchingBase, RunStateFCR31, FcrCondition);
            bool onTrue = op.Index == OpIndexes.ASM_BC1T || op.Index == OpIndexes.ASM_BC1TL;
            return onTrue ? x.JnzRel32Placeholder() : x.JzRel32Placeholder();
        }

        // The bus access of a COP1 load/store the inline path refused (CPU/FPU.cs's).
        private static int MemoryLoadCop1(CPU cpu, ulong address, int op, int ft)
        {
            bool fr = (cpu.CPr[CPU.Status] & 0x04000000UL) != 0;
            int result;
            switch (op)
            {
                case OpIndexes.ASM_LWC1:
                {
                    if ((result = cpu.bus.Read_CPU(cpu, address, CPU.DATA, 32)) != 0) return result;
                    uint word = cpu.GPr[CPU.DATA].u32;
                    int slot = fr ? ft : ft & ~1;
                    int shift = fr ? 0 : (ft & 1) << 5;
                    ulong mask = 0xffffffffUL << shift;
                    cpu.FPU_REGISTERS[slot] = (cpu.FPU_REGISTERS[slot] & ~mask) | ((ulong)word << shift);
                    return 0;
                }
                case OpIndexes.ASM_LDC1:
                    if ((result = cpu.bus.Read_CPU(cpu, address, CPU.DATA, 64)) != 0) return result;
                    cpu.FPU_REGISTERS[fr ? ft : ft & ~1] = cpu.GPr[CPU.DATA].u64;
                    return 0;
                default:
                    cpu.LastError = $"VR4300 recompiler: no slow load for op {op}.";
                    return CPU.HardwareUnavailable;
            }
        }

        private static int MemoryStoreCop1(CPU cpu, ulong address, int op, int ft)
        {
            bool fr = (cpu.CPr[CPU.Status] & 0x04000000UL) != 0;
            int result;
            uint bytes;
            switch (op)
            {
                case OpIndexes.ASM_SWC1:
                    cpu.GPr[CPU.DATA].u64 = (uint)(fr ? cpu.FPU_REGISTERS[ft] : cpu.FPU_REGISTERS[ft & ~1] >> ((ft & 1) << 5));
                    result = cpu.bus.Write_CPU(cpu, address, CPU.DATA, 32);
                    bytes = 4;
                    break;
                case OpIndexes.ASM_SDC1:
                    cpu.GPr[CPU.DATA].u64 = cpu.FPU_REGISTERS[fr ? ft : ft & ~1];
                    result = cpu.bus.Write_CPU(cpu, address, CPU.DATA, 64);
                    bytes = 8;
                    break;
                default:
                    cpu.LastError = $"VR4300 recompiler: no slow store for op {op}.";
                    return CPU.HardwareUnavailable;
            }
            if (result != 0)
                return result;
            if (cpu.tlb.Translate(address, true, out uint physical, out _, out byte type) == 0 &&
                (type == Memory.TLB.BackingRAM || type == Memory.TLB.BackingSP))
                InvalidatePhysicalWrite(physical, bytes);
            return 0;
        }
    }
}
