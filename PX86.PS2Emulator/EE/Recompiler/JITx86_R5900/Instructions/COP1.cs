using PX86;
using static global::PX86.PS2Emulator.EE.EE;


namespace PX86.PS2Emulator.EE
{
    public static unsafe partial class JITx86
    {
        public static partial class Instructions
        {
    public static class COP1
    {
        // [0] = MXCSR as found, [1] = standalone nearest, [2] = chain nearest.
        // The chain enters with MXCSR control = 0xFFC0; its sticky status is saved
        // separately and restored after DIV/SQRT. The EE runs on one thread.
        private static readonly uint* FpuMxcsrScratch = AllocateFpuMxcsrScratch();
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static uint* AllocateFpuMxcsrScratch()
        {
            uint* scratch = (uint*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(16);
            scratch[2] = 0x9FC0u;
            // A chain block runs under the EE chain's 0xFFC0 (EeThreadMxcsr): restored from
            // here, with no STMXCSR to save it first.
            scratch[3] = 0xFFC0u;
            return scratch;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitNearestMxcsr(X64Emitter x, X64RegPlan p)
        {
            x.MovReg64Imm64(p.T2, (long)FpuMxcsrScratch);
            if (p.CompileMode != X86CompileMode.Chain)
                x.Stmxcsr(p.T2, 0);
            if (p.CompileMode != X86CompileMode.Chain)
            {
                // Standalone blocks inherit the caller's MXCSR control word.
                x.Mov32(p.T1, p.T2, 0);
                x.And32Imm(p.T1, ~0x6000);
                x.MovMem32(p.T2, 4, p.T1);
            }
            x.Ldmxcsr(p.T2, p.CompileMode == X86CompileMode.Chain ? 8 : 4);
        }
        private static int GprOff(int r) => X64RegPlan.GprOffset(r);
        private const int FprShift = X64RegPlan.RegisterFloatShift;    // RegisterFloat = 4
        private static int FcrOff(int r) => X64RegPlan.FcrOffset(r);

        private const uint FpuFlagC  = 0x00800000u;
        private const uint FpuFlagI  = 0x00020000u;
        private const uint FpuFlagD  = 0x00010000u;
        private const uint FpuFlagO  = 0x00008000u;
        private const uint FpuFlagU  = 0x00004000u;
        private const uint FpuFlagSI = 0x00000040u;
        private const uint FpuFlagSD = 0x00000020u;
        private const uint FpuFlagSO = 0x00000010u;
        private const uint FpuFlagSU = 0x00000008u;
        private const uint PosInfinity = 0x7F800000u;
        private const uint PosFmax     = 0x7F7FFFFFu;

        private static readonly X86NativeEmitter[] Emitters = BuildEmitters();

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static X86NativeEmitter[] BuildEmitters()
        {
            X86NativeEmitter[] table = new X86NativeEmitter[4096];
            table[R5900.OpIndexes.ASM_LWC1] = Emitx86_LWC1;
            table[R5900.OpIndexes.ASM_SWC1] = Emitx86_SWC1;
            table[R5900.OpIndexes.ASM_MFC1] = Emitx86_MFC1;
            table[R5900.OpIndexes.ASM_MTC1] = Emitx86_MTC1;
            table[R5900.OpIndexes.ASM_CFC1] = Emitx86_CFC1;
            table[R5900.OpIndexes.ASM_CTC1] = Emitx86_CTC1;
            table[R5900.OpIndexes.ASM_BC1F] = Emitx86_BC1F;
            table[R5900.OpIndexes.ASM_BC1FL] = Emitx86_BC1FL;
            table[R5900.OpIndexes.ASM_BC1T] = Emitx86_BC1T;
            table[R5900.OpIndexes.ASM_BC1TL] = Emitx86_BC1TL;
            table[R5900.OpIndexes.ASM_ABS_S] = Emitx86_ABS_S;
            table[R5900.OpIndexes.ASM_MOV_S] = Emitx86_MOV_S;
            table[R5900.OpIndexes.ASM_NEG_S] = Emitx86_NEG_S;
            table[R5900.OpIndexes.ASM_MAX_S] = Emitx86_MAX_S;
            table[R5900.OpIndexes.ASM_MIN_S] = Emitx86_MIN_S;
            table[R5900.OpIndexes.ASM_C_F_S] = Emitx86_C_F_S;
            table[R5900.OpIndexes.ASM_ADD_S] = Emitx86_ADD_S;
            table[R5900.OpIndexes.ASM_SUB_S] = Emitx86_SUB_S;
            table[R5900.OpIndexes.ASM_ADDA_S] = Emitx86_ADDA_S;
            table[R5900.OpIndexes.ASM_SUBA_S] = Emitx86_SUBA_S;
            table[R5900.OpIndexes.ASM_SQRT_S] = Emitx86_SQRT_S;
            table[R5900.OpIndexes.ASM_RSQRT_S] = Emitx86_RSQRT_S;
            table[R5900.OpIndexes.ASM_MUL_S] = Emitx86_MUL_S;
            table[R5900.OpIndexes.ASM_MULA_S] = Emitx86_MULA_S;
            table[R5900.OpIndexes.ASM_MADD_S] = Emitx86_MADD_S;
            table[R5900.OpIndexes.ASM_MADDA_S] = Emitx86_MADDA_S;
            table[R5900.OpIndexes.ASM_MSUB_S] = Emitx86_MSUB_S;
            table[R5900.OpIndexes.ASM_MSUBA_S] = Emitx86_MSUBA_S;
            table[R5900.OpIndexes.ASM_DIV_S] = Emitx86_DIV_S;
            table[R5900.OpIndexes.ASM_CVT_S_W] = Emitx86_CVT_S_W;
            table[R5900.OpIndexes.ASM_CVT_W_S] = Emitx86_CVT_W_S;
            table[R5900.OpIndexes.ASM_C_EQ_S] = Emitx86_C_EQ_S;
            table[R5900.OpIndexes.ASM_C_LE_S] = Emitx86_C_LE_S;
            table[R5900.OpIndexes.ASM_C_LT_S] = Emitx86_C_LT_S;
            return table;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emit(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            int index = op.Index;
            if ((uint)index >= (uint)Emitters.Length)
                return false;

            X86NativeEmitter emitter = Emitters[index];
            return emitter != null && emitter(x, p, ref op);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_LWC1(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            Instructions.EE.EmitCop1MemoryCall(x, p, ref op, store: false);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_SWC1(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            Instructions.EE.EmitCop1MemoryCall(x, p, ref op, store: true);
            return true;
        }

        // mfc1 rt, fs: GPr[rt].s64_1 = FPr[fs].s32
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_MFC1(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rt == 0)
                return true;

            x.Movsxd64FromMem32(p.T0, p.FPrBase, p.FprOffsetFromBase(op.Fs << FprShift));
            x.MovMem64(p.GPrBase, GprOff(op.Rt), p.T0);
            return true;
        }

        // mtc1 rt, fs: FPr[fs].u32 = GPr[rt].u32_1
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_MTC1(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            x.Mov32(p.T0, p.GPrBase, GprOff(op.Rt));
            x.MovMem32(p.FPrBase, p.FprOffsetFromBase(op.Fs << FprShift), p.T0);
            return true;
        }

        // cfc1 rt, fs:
        //   fs == 31 -> GPr[rt].s64_1 = (FCr[31] & 0x0083C078) | 0x01000001 (always-0/always-1 bits)
        //   fs == 0  -> GPr[rt].s64_1 = 0x2E30
        //   else     -> GPr[rt].s64_1 = 0
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_CFC1(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Rt == 0)
                return true;

            if (op.Fs == 31)
            {
                x.Mov32(p.T0, p.FCrBase, p.FcrOffsetFromBase(FcrOff(31)));
                x.And32Imm(p.T0, 0x0083C078);
                x.Or32Imm(p.T0, 0x01000001);
                x.SignExtend32To64(p.T0);
                x.MovMem64(p.GPrBase, GprOff(op.Rt), p.T0);
                return true;
            }

            x.MovMem64Imm32(p.GPrBase, GprOff(op.Rt), op.Fs == 0 ? 0x2E30 : 0);
            return true;
        }

        // ctc1 rt, fs: if fs == 31, FCr[31].u32 = GPr[rt].u32_1
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_CTC1(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Fs != 31)
                return true;

            x.Mov32(p.T0, p.GPrBase, GprOff(op.Rt));
            x.MovMem32(p.FCrBase, p.FcrOffsetFromBase(FcrOff(31)), p.T0);
            return true;
        }

        // COP1 branch instructions are block-control instructions, not raw FPU ops.
        // The scanner/branch owner must emit branch+delay-slot shaped terminal paths.
        // Do not use generic BranchTaken/BranchNotTaken fields here.
        public static bool Emitx86_BC1F(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)  => true;
        public static bool Emitx86_BC1FL(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => true;
        public static bool Emitx86_BC1T(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)  => true;
        public static bool Emitx86_BC1TL(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op) => true;

        // abs.s fd, fs:
        // FPr[fd].u32 = FPr[fs].u32 & 0x7FFFFFFF
        // FCr[31].u32 &= ~(O | U)
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_ABS_S(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            x.Mov32(p.T0, p.FPrBase, p.FprOffsetFromBase(op.Fs << FprShift));
            x.And32Imm(p.T0, 0x7FFFFFFF);
            x.MovMem32(p.FPrBase, p.FprOffsetFromBase(op.Fd << FprShift), p.T0);
            if (!p.FpuFlagsDead) ClearFcr31(x, p, FpuFlagO | FpuFlagU);
            return true;
        }

        // mov.s fd, fs: raw u32 move
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_MOV_S(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            if (op.Fd == op.Fs)
                return true;

            x.Mov32(p.T0, p.FPrBase, p.FprOffsetFromBase(op.Fs << FprShift));
            x.MovMem32(p.FPrBase, p.FprOffsetFromBase(op.Fd << FprShift), p.T0);
            return true;
        }

        // neg.s fd, fs:
        // FPr[fd].u32 = FPr[fs].u32 ^ 0x80000000
        // FCr[31].u32 &= ~(O | U)
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_NEG_S(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            x.Mov32(p.T0, p.FPrBase, p.FprOffsetFromBase(op.Fs << FprShift));
            x.Xor32Imm(p.T0, unchecked((int)0x80000000u));
            x.MovMem32(p.FPrBase, p.FprOffsetFromBase(op.Fd << FprShift), p.T0);
            if (!p.FpuFlagsDead) ClearFcr31(x, p, FpuFlagO | FpuFlagU);
            return true;
        }

        // max.s fd, fs, ft:
        // uint fs=FPr[fs].u32, ft=FPr[ft].u32;
        // FPr[fd].u32=((int)fs<0&&(int)ft<0)?((int)fs<(int)ft?fs:ft):((int)fs>(int)ft?fs:ft);
        // FCr[31].u32 &= ~(O | U)
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_MAX_S(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            EmitPs2MinMaxS(x, p, ref op, max: true);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_MIN_S(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            EmitPs2MinMaxS(x, p, ref op, max: false);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_C_F_S(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            ClearFcr31(x, p, FpuFlagC);
            return true;
        }


        // COP1 hot ops must emit native x86/SSE inline.  No managed helper calls.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_ADD_S(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            EmitFpuBinaryToFprFast(x, p, ref op, FpuBinaryOp.Add, FpuFlagO | FpuFlagSO, FpuFlagU | FpuFlagSU);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_SUB_S(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            EmitFpuBinaryToFprFast(x, p, ref op, FpuBinaryOp.Sub, FpuFlagO | FpuFlagSO, FpuFlagU | FpuFlagSU);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_ADDA_S(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            EmitFpuBinaryToFAccFast(x, p, ref op, FpuBinaryOp.Add, FpuFlagO | FpuFlagSO, FpuFlagU | FpuFlagSU);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_SUBA_S(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            EmitFpuBinaryToFAccFast(x, p, ref op, FpuBinaryOp.Sub, FpuFlagO | FpuFlagSO, FpuFlagU | FpuFlagSU);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_SQRT_S(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // Fast path: finite positive normalized input.  Exceptional PS2 cases branch out.
            ClearFcr31(x, p, FpuFlagI | FpuFlagD);
            x.Mov32(p.T0, p.FPrBase, p.FprOffsetFromBase(op.Ft << FprShift));
            x.MovReg32Reg32(p.T1, p.T0);
            x.And32Imm(p.T1, 0x7F800000);
            x.Cmp32Imm(p.T1, 0);
            int slowZeroOrDenormal = x.JzRel32Placeholder();
            x.Cmp32Imm(p.T1, unchecked((int)PosInfinity));
            int slowInfNan = x.JeRel32Placeholder();
            x.Test32Imm(p.T0, unchecked((int)0x80000000u));
            int slowNegative = x.JnzRel32Placeholder();

            x.MovdXmmFromReg32(0, p.T0);
            // DIV.S/SQRT.S round to nearest (the rest of the FPU chops): save MXCSR, clear RC
            // for this one op, restore.
            EmitNearestMxcsr(x, p);
            x.Sqrtss(0, 0);
            x.Ldmxcsr(p.T2, p.CompileMode == X86CompileMode.Chain ? 12 : 0);
            x.MovdReg32FromXmm(p.T0, 0);
            x.MovMem32(p.FPrBase, p.FprOffsetFromBase(op.Fd << FprShift), p.T0);
            int done = x.JmpRel32Placeholder();

            x.PatchRel32(slowZeroOrDenormal, x.Position);
            x.MovReg32Reg32(p.T1, p.T0);
            x.And32Imm(p.T1, 0x7F800000);
            x.Cmp32Imm(p.T1, 0);
            int slowNonZero = x.JnzRel32Placeholder();
            x.And32Imm(p.T0, unchecked((int)0x80000000u));
            x.MovMem32(p.FPrBase, p.FprOffsetFromBase(op.Fd << FprShift), p.T0);
            int slowDoneZero = x.JmpRel32Placeholder();

            x.PatchRel32(slowNonZero, x.Position);
            x.PatchRel32(slowInfNan, x.Position);
            x.PatchRel32(slowNegative, x.Position);
            x.Test32Imm(p.T0, unchecked((int)0x80000000u));
            int slowPositive = x.JzRel32Placeholder();
            OrFcr31(x, p, FpuFlagI | FpuFlagSI);
            x.And32Imm(p.T0, 0x7FFFFFFF);
            x.PatchRel32(slowPositive, x.Position);
            EmitFpuDoubleNormalizeBits(x, p.T0);
            x.MovdXmmFromReg32(0, p.T0);
            // DIV.S/SQRT.S round to nearest (the rest of the FPU chops): save MXCSR, clear RC
            // for this one op, restore.
            EmitNearestMxcsr(x, p);
            x.Sqrtss(0, 0);
            x.Ldmxcsr(p.T2, p.CompileMode == X86CompileMode.Chain ? 12 : 0);
            x.MovdReg32FromXmm(p.T0, 0);
            x.MovMem32(p.FPrBase, p.FprOffsetFromBase(op.Fd << FprShift), p.T0);

            x.PatchRel32(slowDoneZero, x.Position);
            x.PatchRel32(done, x.Position);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_RSQRT_S(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // Fast path: finite normalized positive divisor. Classify Ft once and
            // reuse the already-loaded bits in every exceptional path.
            ClearFcr31(x, p, FpuFlagD | FpuFlagI);
            x.Mov32(p.T1, p.FPrBase, p.FprOffsetFromBase(op.Ft << FprShift));
            x.MovReg32Reg32(p.T2, p.T1);
            x.And32Imm(p.T2, 0x7F800000);
            x.Cmp32Imm(p.T2, 0);
            int zeroOrDenormal = x.JzRel32Placeholder();
            x.Test32Imm(p.T1, unchecked((int)0x80000000u));
            int negative = x.JnzRel32Placeholder();
            x.Cmp32Imm(p.T2, unchecked((int)PosInfinity));
            int infOrNan = x.JeRel32Placeholder();

            EmitLoadFpuDoubleToXmmFastFinite(x, p, op.Fs, p.T0, 0);
            x.MovdXmmFromReg32(1, p.T1);
            x.Sqrtss(1, 1);
            x.Divss(0, 1);
            x.MovdReg32FromXmm(p.T0, 0);
            EmitNormalizeFpuResultBits(x, p, p.T0, 0, 0);
            x.MovMem32(p.FPrBase, p.FprOffsetFromBase(op.Fd << FprShift), p.T0);
            int doneFast = x.JmpRel32Placeholder();

            x.PatchRel32(zeroOrDenormal, x.Position);
            OrFcr31(x, p, FpuFlagD | FpuFlagSD);
            x.MovReg32Reg32(p.T0, p.T1);
            x.And32Imm(p.T0, unchecked((int)0x80000000u));
            x.Or32Imm(p.T0, unchecked((int)PosFmax));
            x.MovMem32(p.FPrBase, p.FprOffsetFromBase(op.Fd << FprShift), p.T0);
            int doneZero = x.JmpRel32Placeholder();

            // Negative finite divisor: set I/SI, then use its absolute value.
            x.PatchRel32(negative, x.Position);
            OrFcr31(x, p, FpuFlagI | FpuFlagSI);
            x.And32Imm(p.T1, 0x7FFFFFFF);
            int normalizedSlow = x.JmpRel32Placeholder();

            // Inf/NaN divisor reaches the same normalized slow arithmetic path.
            x.PatchRel32(infOrNan, x.Position);
            x.PatchRel32(normalizedSlow, x.Position);
            EmitFpuDoubleNormalizeBits(x, p.T1);
            x.MovdXmmFromReg32(1, p.T1);
            x.Sqrtss(1, 1);
            EmitLoadFpuDoubleToXmm(x, p, op.Fs, p.T0, 0);
            x.Divss(0, 1);
            x.MovdReg32FromXmm(p.T0, 0);
            EmitNormalizeFpuResultBits(x, p, p.T0, 0, 0);
            x.MovMem32(p.FPrBase, p.FprOffsetFromBase(op.Fd << FprShift), p.T0);

            x.PatchRel32(doneZero, x.Position);
            x.PatchRel32(doneFast, x.Position);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_MUL_S(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            EmitFpuBinaryToFprFast(x, p, ref op, FpuBinaryOp.Mul, FpuFlagO | FpuFlagSO, FpuFlagU | FpuFlagSU);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_MULA_S(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            EmitFpuBinaryToFAccFast(x, p, ref op, FpuBinaryOp.Mul, FpuFlagO | FpuFlagSO, FpuFlagU | FpuFlagSU);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_MADD_S(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            EmitFpuMulAccumulateToFprFast(x, p, ref op, subtract: false);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_MADDA_S(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            EmitFpuMulAccumulateToFAccFast(x, p, ref op, subtract: false);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_MSUB_S(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            EmitFpuMulAccumulateToFprFast(x, p, ref op, subtract: true);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_MSUBA_S(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            EmitFpuMulAccumulateToFAccFast(x, p, ref op, subtract: true);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_DIV_S(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            ClearFcr31(x, p, FpuFlagD | FpuFlagI);
            x.Mov32(p.T1, p.FPrBase, p.FprOffsetFromBase(op.Ft << FprShift));
            x.MovReg32Reg32(p.T2, p.T1);
            x.And32Imm(p.T2, 0x7F800000);
            x.Cmp32Imm(p.T2, 0);
            int zeroDivisor = x.JzRel32Placeholder();
            x.Cmp32Imm(p.T2, unchecked((int)PosInfinity));
            int abnormalDivisor = x.JeRel32Placeholder();

            // Common normalized finite divisor path.
            EmitLoadFpuDoubleToXmmFastFinite(x, p, op.Fs, p.T0, 0);
            x.MovdXmmFromReg32(1, p.T1);
            // DIV.S/SQRT.S round to nearest (the rest of the FPU chops): save MXCSR, clear RC
            // for this one op, restore.
            EmitNearestMxcsr(x, p);
            x.Divss(0, 1);
            x.Ldmxcsr(p.T2, p.CompileMode == X86CompileMode.Chain ? 12 : 0);
            x.MovdReg32FromXmm(p.T0, 0);
            EmitNormalizeFpuResultBits(x, p, p.T0, 0, 0);
            x.MovMem32(p.FPrBase, p.FprOffsetFromBase(op.Fd << FprShift), p.T0);
            int doneFast = x.JmpRel32Placeholder();

            // Inf/NaN divisor: reuse the already-loaded Ft bits instead of reloading
            // and reclassifying the divisor in EmitDivSlowInline.
            x.PatchRel32(abnormalDivisor, x.Position);
            EmitLoadFpuDoubleToXmm(x, p, op.Fs, p.T0, 0);
            EmitFpuDoubleNormalizeBits(x, p.T1);
            x.MovdXmmFromReg32(1, p.T1);
            // DIV.S/SQRT.S round to nearest (the rest of the FPU chops): save MXCSR, clear RC
            // for this one op, restore.
            EmitNearestMxcsr(x, p);
            x.Divss(0, 1);
            x.Ldmxcsr(p.T2, p.CompileMode == X86CompileMode.Chain ? 12 : 0);
            x.MovdReg32FromXmm(p.T0, 0);
            EmitNormalizeFpuResultBits(x, p, p.T0, 0, 0);
            x.MovMem32(p.FPrBase, p.FprOffsetFromBase(op.Fd << FprShift), p.T0);
            int doneAbnormal = x.JmpRel32Placeholder();

            // Zero/denormal divisor: Ft is already in T1 and its zero exponent is
            // already known, so only classify Fs for the required I/D flag result.
            x.PatchRel32(zeroDivisor, x.Position);
            x.Mov32(p.T0, p.FPrBase, p.FprOffsetFromBase(op.Fs << FprShift));
            x.MovReg32Reg32(p.T2, p.T0);
            x.And32Imm(p.T2, 0x7F800000);
            x.Cmp32Imm(p.T2, 0);
            int fsNonZero = x.JnzRel32Placeholder();
            OrFcr31(x, p, FpuFlagI | FpuFlagSI);
            int flagsDone = x.JmpRel32Placeholder();
            x.PatchRel32(fsNonZero, x.Position);
            OrFcr31(x, p, FpuFlagD | FpuFlagSD);
            x.PatchRel32(flagsDone, x.Position);
            x.Xor32RegReg(p.T0, p.T1);
            x.And32Imm(p.T0, unchecked((int)0x80000000u));
            x.Or32Imm(p.T0, unchecked((int)PosFmax));
            x.MovMem32(p.FPrBase, p.FprOffsetFromBase(op.Fd << FprShift), p.T0);

            x.PatchRel32(doneAbnormal, x.Position);
            x.PatchRel32(doneFast, x.Position);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_CVT_S_W(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            // int32 bits -> scalar float; finite integer conversion cannot produce Inf/NaN, so no FpuDouble input normalization is needed.
            x.Mov32(p.T0, p.FPrBase, p.FprOffsetFromBase(op.Fs << FprShift));
            x.Cvtsi2ssFromReg32(0, p.T0);
            x.MovdReg32FromXmm(p.T0, 0);
            // The output cannot overflow or underflow: nonzero int32 magnitudes
            // are at least 1 and at most 2^31. Preserve the existing FCR31 bits.
            x.MovMem32(p.FPrBase, p.FprOffsetFromBase(op.Fd << FprShift), p.T0);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_CVT_W_S(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            x.Mov32(p.T0, p.FPrBase, p.FprOffsetFromBase(op.Fs << FprShift));        // fs bits
            x.MovReg32Reg32(p.T1, p.T0);
            x.And32Imm(p.T1, 0x7F800000);
            x.Cmp32Imm(p.T1, 0x4E800000);
            int clamp = x.JgRel32Placeholder();

            // FPr[fd].s32 = (int)FPr[fs].f32;  // truncate toward zero
            x.MovdXmmFromReg32(0, p.T0);
            x.Cvttss2siReg32FromXmm(p.T1, 0);
            x.MovMem32(p.FPrBase, p.FprOffsetFromBase(op.Fd << FprShift), p.T1);
            int done = x.JmpRel32Placeholder();

            x.PatchRel32(clamp, x.Position);
            x.Test32Imm(p.T0, unchecked((int)0x80000000u));
            int negative = x.JnzRel32Placeholder();
            x.MovReg32Imm32(p.T1, 0x7FFFFFFF);
            x.MovMem32(p.FPrBase, p.FprOffsetFromBase(op.Fd << FprShift), p.T1);
            int donePositive = x.JmpRel32Placeholder();

            x.PatchRel32(negative, x.Position);
            x.MovReg32Imm32(p.T1, unchecked((int)0x80000000u));
            x.MovMem32(p.FPrBase, p.FprOffsetFromBase(op.Fd << FprShift), p.T1);

            x.PatchRel32(donePositive, x.Position);
            x.PatchRel32(done, x.Position);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_C_EQ_S(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            EmitFpuCompareSetC(x, p, ref op, FpuCompareOp.Equal);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_C_LE_S(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            EmitFpuCompareSetC(x, p, ref op, FpuCompareOp.LessEqual);
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static bool Emitx86_C_LT_S(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            EmitFpuCompareSetC(x, p, ref op, FpuCompareOp.LessThan);
            return true;
        }



        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitPs2MinMaxS(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, bool max)
        {
            // Integer-bit PS2 min/max semantics with CMOV instead of two branch diamonds.
            x.Mov32(p.T0, p.FPrBase, p.FprOffsetFromBase(op.Fs << FprShift));
            x.Mov32(p.T1, p.FPrBase, p.FprOffsetFromBase(op.Ft << FprShift));
            x.MovReg32Reg32(p.T2, p.T1);                 // result defaults to ft
            x.MovReg32Reg32(X64Reg.R10, p.T0);
            x.And32RegReg(X64Reg.R10, p.T1);
            x.Test32Imm(X64Reg.R10, unchecked((int)0x80000000u));
            int normal = x.JzRel32Placeholder();
            x.Cmp32RegReg(p.T0, p.T1);
            if (max) x.Cmovl32RegReg(p.T2, p.T0); else x.Cmovg32RegReg(p.T2, p.T0);
            int done = x.JmpRel32Placeholder();
            x.PatchRel32(normal, x.Position);
            x.Cmp32RegReg(p.T0, p.T1);
            if (max) x.Cmovg32RegReg(p.T2, p.T0); else x.Cmovl32RegReg(p.T2, p.T0);
            x.PatchRel32(done, x.Position);
            x.MovMem32(p.FPrBase, p.FprOffsetFromBase(op.Fd << FprShift), p.T2);
            if (!p.FpuFlagsDead) ClearFcr31(x, p, FpuFlagO | FpuFlagU);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFpuBinaryToFprFast(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, FpuBinaryOp binOp, uint overflowFlags, uint underflowFlags)
        {
            if (p.CompileMode == X86CompileMode.Chain)
            {
                EmitFpuArithmetic(x, p, ref op, binOp, false, false, p.FPrBase, p.FprOffsetFromBase(op.Fd << FprShift));
                return;
            }
            EmitLoadFpuDoubleToXmmFastFinite(x, p, op.Fs, p.T0, 0);
            EmitLoadFpuDoubleToXmmFastFinite(x, p, op.Ft, p.T1, 1);
            EmitFpuBinaryXmm(x, binOp);
            x.MovdReg32FromXmm(p.T0, 0);
            EmitNormalizeFpuResultBits(x, p, p.T0, overflowFlags, underflowFlags);
            x.MovMem32(p.FPrBase, p.FprOffsetFromBase(op.Fd << FprShift), p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFpuBinaryToFAccFast(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, FpuBinaryOp binOp, uint overflowFlags, uint underflowFlags)
        {
            if (p.CompileMode == X86CompileMode.Chain)
            {
                EmitFpuArithmetic(x, p, ref op, binOp, false, false, p.FAccBase, p.FAccOffsetFromBase(0));
                return;
            }
            EmitLoadFpuDoubleToXmmFastFinite(x, p, op.Fs, p.T0, 0);
            EmitLoadFpuDoubleToXmmFastFinite(x, p, op.Ft, p.T1, 1);
            EmitFpuBinaryXmm(x, binOp);
            x.MovdReg32FromXmm(p.T0, 0);
            EmitNormalizeFpuResultBits(x, p, p.T0, overflowFlags, underflowFlags);
            x.MovMem32(p.FAccBase, p.FAccOffsetFromBase(0), p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFpuMulAccumulateToFprFast(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, bool subtract)
        {
            if (p.CompileMode == X86CompileMode.Chain)
            {
                EmitFpuArithmetic(x, p, ref op, FpuBinaryOp.Mul, true, subtract, p.FPrBase, p.FprOffsetFromBase(op.Fd << FprShift));
                return;
            }
            EmitLoadFpuDoubleToXmmFastFinite(x, p, op.Fs, p.T0, 0);
            EmitLoadFpuDoubleToXmmFastFinite(x, p, op.Ft, p.T1, 1);
            x.Mulss(0, 1);
            x.MovdReg32FromXmm(p.T0, 0);
            EmitFpuDoubleNormalizeBits(x, p.T0);
            x.MovdXmmFromReg32(0, p.T0);
            x.MovdXmmFromMem32(1, p.FAccBase, p.FAccOffsetFromBase(0));
            if (subtract) x.Subss(1, 0); else x.Addss(1, 0);
            x.MovdReg32FromXmm(p.T0, 1);
            EmitNormalizeFpuResultBits(x, p, p.T0, FpuFlagO | FpuFlagSO, FpuFlagU | FpuFlagSU);
            x.MovMem32(p.FPrBase, p.FprOffsetFromBase(op.Fd << FprShift), p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFpuMulAccumulateToFAccFast(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, bool subtract)
        {
            if (p.CompileMode == X86CompileMode.Chain)
            {
                EmitFpuArithmetic(x, p, ref op, FpuBinaryOp.Mul, true, subtract, p.FAccBase, p.FAccOffsetFromBase(0));
                return;
            }
            EmitLoadFpuDoubleToXmmFastFinite(x, p, op.Fs, p.T0, 0);
            EmitLoadFpuDoubleToXmmFastFinite(x, p, op.Ft, p.T1, 1);
            x.Mulss(0, 1);
            // See EmitFpuMulAccumulateToFprFast -- same missing product normalization.
            x.MovdReg32FromXmm(p.T0, 0);
            EmitFpuDoubleNormalizeBits(x, p.T0);
            x.MovdXmmFromReg32(0, p.T0);
            x.MovdXmmFromMem32(1, p.FAccBase, p.FAccOffsetFromBase(0));
            if (subtract) x.Subss(1, 0); else x.Addss(1, 0);
            x.MovdReg32FromXmm(p.T0, 1);
            EmitNormalizeFpuResultBits(x, p, p.T0, FpuFlagO | FpuFlagSO, FpuFlagU | FpuFlagSU);
            x.MovMem32(p.FAccBase, p.FAccOffsetFromBase(0), p.T0);
        }

        private delegate void FpuBinaryEmitter(X64Emitter x);

        private static readonly FpuBinaryEmitter[] FpuBinaryEmitters =
        {
            static x => x.Addss(0, 1),
            static x => x.Subss(0, 1),
            static x => x.Mulss(0, 1)
        };

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFpuBinaryXmm(X64Emitter x, FpuBinaryOp binOp)
        {
            FpuBinaryEmitters[(int)binOp](x);
        }

        // One unsigned check for both exceptional exponents (0 and 255): (bits << 1) puts
        // the exponent in the top byte, adding 1 << 24 wraps 255 to 0 and takes 0 to 1
        // with nothing carried in from the mantissa, so the sum is below 2 << 24 exactly
        // for those two. One LEA forms it; the jump is taken for them.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static int EmitExceptionalExponentJump(X64Emitter x, X64Reg temp, X64Reg bits)
        {
            x.Lea32BaseIndexDisp(temp, bits, bits, 0x01000000);
            x.Cmp32Imm(temp, 0x01FFFFFF);
            return x.JbeRel32Placeholder();
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitLoadFpuDoubleToXmmFastFinite(X64Emitter x, X64RegPlan p, int freg, X64Reg temp, byte xmm)
        {
            // Cached operands are already PS2-normalized; the raw bank remains
            // authoritative for transfers and all paths outside straight-line COP1.
            if (X86InstructionSet.FpuOperandCache.TryLoad(x, p, freg, xmm)) return;
            // A preceding producer has already canonicalized every possible result
            // (including signed zero/overflow). Raw transfers never set this bit.
            if ((p.FpuNormalizedMask & (1u << freg)) != 0)
            {
                x.MovdXmmFromMem32(xmm, p.FPrBase, p.FprOffsetFromBase(freg << FprShift));
                X86InstructionSet.FpuOperandCache.RememberRead(x, p, freg, xmm);
                return;
            }
            x.Mov32(temp, p.FPrBase, p.FprOffsetFromBase(freg << FprShift));
            int exceptional = EmitExceptionalExponentJump(x, X64Reg.R10, temp);
            // An exponent of 0 or 255 is canonicalized after the block body, then rejoins
            // at the MOVD: a normal operand runs straight through.
            int canonical = x.Position;
            x.MovdXmmFromReg32(xmm, temp);
            x.AddColdPath(exceptional, c =>
            {
                // Signed zeros already have the exact PS2-normalized encoding.
                c.MovReg32Reg32(X64Reg.R10, temp);
                c.And32Imm(X64Reg.R10, 0x7FFFFFFF);
                c.Cmp32Imm(X64Reg.R10, 0);
                int signedZero = c.JzRel32Placeholder();
                EmitFpuDoubleNormalizeBits(c, temp);
                c.PatchRel32(signedZero, c.Position);
                c.PatchRel32(c.JmpRel32Placeholder(), canonical);
            });
            X86InstructionSet.FpuOperandCache.RememberRead(x, p, freg, xmm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitDivSlowInline(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            x.Mov32(p.T1, p.FPrBase, p.FprOffsetFromBase(op.Ft << FprShift));
            x.MovReg32Reg32(p.T2, p.T1);
            x.And32Imm(p.T2, 0x7F800000);
            x.Cmp32Imm(p.T2, 0);
            int zeroDivisor = x.JzRel32Placeholder();
            EmitLoadFpuDoubleToXmm(x, p, op.Fs, p.T0, 0);
            EmitLoadFpuDoubleToXmm(x, p, op.Ft, p.T1, 1);
            x.Divss(0, 1);
            x.MovdReg32FromXmm(p.T0, 0);
            EmitNormalizeFpuResultBits(x, p, p.T0, 0, 0);
            x.MovMem32(p.FPrBase, p.FprOffsetFromBase(op.Fd << FprShift), p.T0);
            int done = x.JmpRel32Placeholder();

            x.PatchRel32(zeroDivisor, x.Position);
            x.Mov32(p.T0, p.FPrBase, p.FprOffsetFromBase(op.Fs << FprShift));
            x.MovReg32Reg32(p.T2, p.T0);
            x.And32Imm(p.T2, 0x7F800000);
            x.Cmp32Imm(p.T2, 0);
            int fsNonZero = x.JnzRel32Placeholder();
            OrFcr31(x, p, FpuFlagI | FpuFlagSI);
            int flagsDone = x.JmpRel32Placeholder();
            x.PatchRel32(fsNonZero, x.Position);
            OrFcr31(x, p, FpuFlagD | FpuFlagSD);
            x.PatchRel32(flagsDone, x.Position);
            x.Xor32RegReg(p.T0, p.T1);
            x.And32Imm(p.T0, unchecked((int)0x80000000u));
            x.Or32Imm(p.T0, unchecked((int)PosFmax));
            x.MovMem32(p.FPrBase, p.FprOffsetFromBase(op.Fd << FprShift), p.T0);
            x.PatchRel32(done, x.Position);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitRsqrtSlowInline(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op)
        {
            x.Mov32(p.T1, p.FPrBase, p.FprOffsetFromBase(op.Ft << FprShift));
            x.MovReg32Reg32(p.T2, p.T1);
            x.And32Imm(p.T2, 0x7F800000);
            x.Cmp32Imm(p.T2, 0);
            int nonZeroExp = x.JnzRel32Placeholder();
            OrFcr31(x, p, FpuFlagD | FpuFlagSD);
            x.MovReg32Reg32(p.T0, p.T1);
            x.And32Imm(p.T0, unchecked((int)0x80000000u));
            x.Or32Imm(p.T0, unchecked((int)PosFmax));
            x.MovMem32(p.FPrBase, p.FprOffsetFromBase(op.Fd << FprShift), p.T0);
            int doneZero = x.JmpRel32Placeholder();

            x.PatchRel32(nonZeroExp, x.Position);
            x.Test32Imm(p.T1, unchecked((int)0x80000000u));
            int positive = x.JzRel32Placeholder();
            OrFcr31(x, p, FpuFlagI | FpuFlagSI);
            x.And32Imm(p.T1, 0x7FFFFFFF);
            x.PatchRel32(positive, x.Position);
            EmitFpuDoubleNormalizeBits(x, p.T1);
            x.MovdXmmFromReg32(1, p.T1);
            x.Sqrtss(1, 1);
            EmitLoadFpuDoubleToXmm(x, p, op.Fs, p.T0, 0);
            x.Divss(0, 1);
            x.MovdReg32FromXmm(p.T0, 0);
            EmitNormalizeFpuResultBits(x, p, p.T0, 0, 0);
            x.MovMem32(p.FPrBase, p.FprOffsetFromBase(op.Fd << FprShift), p.T0);
            x.PatchRel32(doneZero, x.Position);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFpuMulAccumulateToFpr(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, bool subtract)
        {
            EmitProductBitsToTemp(x, p, ref op, p.T1);
            x.Mov32(p.T0, p.FAccBase, p.FAccOffsetFromBase(0));
            EmitFpuDoubleNormalizeBits(x, p.T0);
            EmitFpuDoubleNormalizeBits(x, p.T1);
            x.MovdXmmFromReg32(0, p.T0);
            x.MovdXmmFromReg32(1, p.T1);
            if (subtract)
                x.Subss(0, 1);
            else
                x.Addss(0, 1);
            x.MovdReg32FromXmm(p.T0, 0);
            EmitNormalizeFpuResultBits(x, p, p.T0, FpuFlagO | FpuFlagSO, FpuFlagU | FpuFlagSU);
            x.MovMem32(p.FPrBase, p.FprOffsetFromBase(op.Fd << FprShift), p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFpuMulAccumulateToFAcc(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, bool subtract)
        {
            EmitProductBitsToTemp(x, p, ref op, p.T1);
            x.Mov32(p.T0, p.FAccBase, p.FAccOffsetFromBase(0));
            EmitFpuDoubleNormalizeBits(x, p.T0);
            EmitFpuDoubleNormalizeBits(x, p.T1);
            x.MovdXmmFromReg32(0, p.T0);
            x.MovdXmmFromReg32(1, p.T1);
            if (subtract)
                x.Subss(0, 1);
            else
                x.Addss(0, 1);
            x.MovdReg32FromXmm(p.T0, 0);
            EmitNormalizeFpuResultBits(x, p, p.T0, FpuFlagO | FpuFlagSO, FpuFlagU | FpuFlagSU);
            x.MovMem32(p.FAccBase, p.FAccOffsetFromBase(0), p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitProductBitsToTemp(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, X64Reg dst)
        {
            EmitLoadFpuDoubleToXmm(x, p, op.Fs, p.T0, 0);
            EmitLoadFpuDoubleToXmm(x, p, op.Ft, p.T1, 1);
            x.Mulss(0, 1);
            x.MovdReg32FromXmm(dst, 0);
        }

        private enum FpuBinaryOp
        {
            Add,
            Sub,
            Mul
        }

        private enum FpuCompareOp
        {
            Equal,
            LessEqual,
            LessThan
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFpuBinaryToFpr(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, FpuBinaryOp binOp, uint overflowFlags, uint underflowFlags)
        {
            EmitLoadFpuDoubleToXmm(x, p, op.Fs, p.T0, 0);
            EmitLoadFpuDoubleToXmm(x, p, op.Ft, p.T1, 1);

            FpuBinaryEmitters[(int)binOp](x);

            x.MovdReg32FromXmm(p.T0, 0);
            EmitNormalizeFpuResultBits(x, p, p.T0, overflowFlags, underflowFlags);
            x.MovMem32(p.FPrBase, p.FprOffsetFromBase(op.Fd << FprShift), p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFpuBinaryToFAcc(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, FpuBinaryOp binOp, uint overflowFlags, uint underflowFlags)
        {
            EmitLoadFpuDoubleToXmm(x, p, op.Fs, p.T0, 0);
            EmitLoadFpuDoubleToXmm(x, p, op.Ft, p.T1, 1);

            FpuBinaryEmitters[(int)binOp](x);

            x.MovdReg32FromXmm(p.T0, 0);
            EmitNormalizeFpuResultBits(x, p, p.T0, overflowFlags, underflowFlags);
            x.MovMem32(p.FAccBase, p.FAccOffsetFromBase(0), p.T0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitLoadFpuDoubleToXmm(X64Emitter x, X64RegPlan p, int freg, X64Reg temp, byte xmm)
        {
            if (X86InstructionSet.FpuOperandCache.TryLoad(x, p, freg, xmm)) return;
            if ((p.FpuNormalizedMask & (1u << freg)) != 0)
            {
                x.MovdXmmFromMem32(xmm, p.FPrBase, p.FprOffsetFromBase(freg << FprShift));
                X86InstructionSet.FpuOperandCache.RememberRead(x, p, freg, xmm);
                return;
            }
            x.Mov32(temp, p.FPrBase, p.FprOffsetFromBase(freg << FprShift));
            EmitFpuDoubleNormalizeBits(x, temp);
            x.MovdXmmFromReg32(xmm, temp);
            X86InstructionSet.FpuOperandCache.RememberRead(x, p, freg, xmm);
        }

        // Mirrors FpuDouble(uint bits):
        //   exp == 0          -> signed zero
        //   exp == 0x7F800000 -> signed PosFmax
        //   else              -> original bits
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFpuDoubleNormalizeBits(X64Emitter x, X64Reg bits)
        {
            // Branchless PS2 FpuDouble normalization:
            //   exp == 0  -> signed zero
            //   exp == FF -> signed max finite
            //   otherwise -> original bits
            // R10 keeps the exponent, T2 builds sign then signed-max candidates.
            x.MovReg32Reg32(X64Reg.R10, bits);
            x.And32Imm(X64Reg.R10, 0x7F800000);
            x.MovReg32Reg32(X64Reg.R11, bits);
            x.And32Imm(X64Reg.R11, unchecked((int)0x80000000u));
            x.Cmp32Imm(X64Reg.R10, 0);
            x.Cmove32RegReg(bits, X64Reg.R11);
            x.Or32Imm(X64Reg.R11, unchecked((int)PosFmax));
            x.Cmp32Imm(X64Reg.R10, unchecked((int)PosInfinity));
            x.Cmove32RegReg(bits, X64Reg.R11);
        }

        // Mirrors NormalizeFpuResult(cpu, ref reg, overflowFlags, underflowFlags)
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitNormalizeFpuResultBits(X64Emitter x, X64RegPlan p, X64Reg bits, uint overflowFlags, uint underflowFlags)
        {
            // Normal finite results are the overwhelming common case. Check the
            // exponent range once and clear the current exception flags directly;
            // preserve the existing exact overflow/denormal/zero handling below.
            X64Reg t2 = p.T2;
            X64Reg fcrBase = p.FCrBase;
            int fcr31 = p.FcrOffsetFromBase(FcrOff(31));
            int exceptional = EmitExceptionalExponentJump(x, t2, bits);
            uint clearMask = 0;
            if ((overflowFlags & FpuFlagO) != 0) clearMask |= FpuFlagO;
            if ((underflowFlags & FpuFlagU) != 0) clearMask |= FpuFlagU;
            if (clearMask != 0)
                x.AndMem32Imm32(fcrBase, fcr31, unchecked((int)~clearMask));
            // An exponent of 0 or 255 is settled after the block body, then rejoins here:
            // a normal result runs straight through.
            int done = x.Position;
            x.AddColdPath(exceptional, c =>
            {
                EmitNormalizeFpuResultRare(c, t2, bits, fcrBase, fcr31, overflowFlags, underflowFlags, clearMask, done);
            });
        }

        // Any result bits: the overflow, underflow or zero they are, its flags, then on at done.
        private static void EmitNormalizeFpuResultRare(X64Emitter c, X64Reg t2, X64Reg bits, X64Reg fcrBase, int fcr31,
            uint overflowFlags, uint underflowFlags, uint clearMask, int done)
        {
            // Overflow: if ((bits & ~sign) == +inf) { bits = sign | PosFmax; FCR31 |= overflowFlags; }
            c.MovReg32Reg32(t2, bits);
            c.And32Imm(t2, 0x7FFFFFFF);
            c.Cmp32Imm(t2, unchecked((int)PosInfinity));
            int noOverflow = c.JnzRel32Placeholder();
            c.And32Imm(bits, unchecked((int)0x80000000u));
            c.Or32Imm(bits, unchecked((int)PosFmax));
            c.OrMem32Imm32(fcrBase, fcr31, unchecked((int)overflowFlags));
            c.PatchRel32(c.JmpRel32Placeholder(), done);

            c.PatchRel32(noOverflow, c.Position);
            // Underflow: if exp == 0 && mantissa != 0 { bits &= sign; clear stale O; set U/SU. }
            c.MovReg32Reg32(t2, bits);
            c.And32Imm(t2, 0x7F800000);
            c.Cmp32Imm(t2, 0);
            int noUnderflow = c.JnzRel32Placeholder();
            c.MovReg32Reg32(t2, bits);
            c.And32Imm(t2, 0x007FFFFF);
            c.Cmp32Imm(t2, 0);
            int zeroMantissa = c.JzRel32Placeholder();
            c.And32Imm(bits, unchecked((int)0x80000000u));
            if ((overflowFlags & FpuFlagO) != 0)
                c.AndMem32Imm32(fcrBase, fcr31, unchecked((int)~FpuFlagO));
            c.OrMem32Imm32(fcrBase, fcr31, unchecked((int)underflowFlags));
            c.PatchRel32(c.JmpRel32Placeholder(), done);

            // Zero result: clear both current O and U in one memory RMW where both apply.
            c.PatchRel32(noUnderflow, c.Position);
            c.PatchRel32(zeroMantissa, c.Position);
            if (clearMask != 0)
                c.AndMem32Imm32(fcrBase, fcr31, unchecked((int)~clearMask));
            c.PatchRel32(c.JmpRel32Placeholder(), done);
        }

        // ADD/SUB/MUL and their accumulating forms in a chain block (denormals are zero, results
        // flush, round to zero). Only the result is tested: an operand with exponent 255 always
        // leaves one with exponent 255 (infinity or NaN; a sum or product never loses it), and a
        // denormal operand already counts as the signed zero it is normalized to. So a result
        // with any other exponent is the one the normalized operands give. Exponent 255 starts
        // over from the register bank -- untouched until the result is stored -- with the
        // operands (and an accumulated product) normalized; exponent 0 is a zero either way.
        private static void EmitFpuArithmetic(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, FpuBinaryOp binOp,
            bool accumulate, bool subtract, X64Reg resultBase, int resultDisp)
        {
            const uint OverflowFlags = FpuFlagO | FpuFlagSO, UnderflowFlags = FpuFlagU | FpuFlagSU, ClearMask = FpuFlagO | FpuFlagU;
            X64Reg t0 = p.T0, t1 = p.T1, t2 = p.T2, fprBase = p.FPrBase, fcrBase = p.FCrBase, accBase = p.FAccBase;
            int fs = p.FprOffsetFromBase(op.Fs << FprShift), ft = p.FprOffsetFromBase(op.Ft << FprShift);
            int fcr31 = p.FcrOffsetFromBase(FcrOff(31)), acc = p.FAccOffsetFromBase(0);
            bool operandsNormalized = (p.FpuNormalizedMask & (1u << op.Fs)) != 0 && (p.FpuNormalizedMask & (1u << op.Ft)) != 0;

            if (!X86InstructionSet.FpuOperandCache.TryLoad(x, p, op.Fs, 0))
                x.MovdXmmFromMem32(0, fprBase, fs);
            int cached = X86InstructionSet.FpuOperandCache.XmmOf(p, op.Ft);
            switch (binOp)
            {
                case FpuBinaryOp.Add: if (cached >= 0) x.Addss(0, (byte)cached); else x.AddssMem(0, fprBase, ft); break;
                case FpuBinaryOp.Sub: if (cached >= 0) x.Subss(0, (byte)cached); else x.SubssMem(0, fprBase, ft); break;
                default: if (cached >= 0) x.Mulss(0, (byte)cached); else x.MulssMem(0, fprBase, ft); break;
            }
            if (accumulate)
            {
                x.MovdXmmFromMem32(1, accBase, acc);
                if (subtract) x.Subss(1, 0); else x.Addss(1, 0);
            }
            x.MovdReg32FromXmm(t0, accumulate ? (byte)1 : (byte)0);
            // Exponent 0 or 255 (EmitExceptionalExponentJump's test, on the bits above it).
            x.Lea32BaseIndexDisp(t2, t0, t0, 0x01000000);
            x.Shr32Imm(t2, 25);
            int exceptional = x.JzRel32Placeholder();
            if (!p.FpuFlagsDead)
                x.AndMem32Imm32(fcrBase, fcr31, unchecked((int)~ClearMask));
            int done = x.Position;
            x.MovMem32(resultBase, resultDisp, t0);
            x.AddColdPath(exceptional, c =>
            {
                if (accumulate || !operandsNormalized)
                {
                    c.Test32Imm(t0, 0x7F800000);
                    int zero = c.JzRel32Placeholder();
                    c.Mov32(t0, fprBase, fs);
                    EmitFpuDoubleNormalizeBits(c, t0);
                    c.MovdXmmFromReg32(0, t0);
                    c.Mov32(t1, fprBase, ft);
                    EmitFpuDoubleNormalizeBits(c, t1);
                    c.MovdXmmFromReg32(1, t1);
                    EmitFpuBinaryXmm(c, binOp);
                    c.MovdReg32FromXmm(t0, 0);
                    if (accumulate)
                    {
                        EmitFpuDoubleNormalizeBits(c, t0);
                        c.MovdXmmFromReg32(0, t0);
                        c.MovdXmmFromMem32(1, accBase, acc);
                        if (subtract) c.Subss(1, 0); else c.Addss(1, 0);
                        c.MovdReg32FromXmm(t0, 1);
                    }
                    c.PatchRel32(zero, c.Position);
                }
                EmitNormalizeFpuResultRare(c, t2, t0, fcrBase, fcr31, OverflowFlags, UnderflowFlags, ClearMask, done);
            });
        }

        // A compare operand in a chain block, normalized without a branch: XMM14 = the largest
        // float, XMM10 = the largest negative one (the VU clamp's bounds). A signed minimum and an
        // unsigned one bring exponent 255 down to them and change nothing else; a denormal
        // compares as zero.
        private static void EmitLoadFpuCompareOperand(X64Emitter x, X64RegPlan p, int freg, byte xmm)
        {
            if (X86InstructionSet.FpuOperandCache.TryLoad(x, p, freg, xmm))
                return;
            x.MovdXmmFromMem32(xmm, p.FPrBase, p.FprOffsetFromBase(freg << FprShift));
            if ((p.FpuNormalizedMask & (1u << freg)) == 0)
            {
                x.Pminsd(xmm, 14);
                x.Pminud(xmm, 10);
            }
            X86InstructionSet.FpuOperandCache.RememberRead(x, p, freg, xmm);
        }

        private delegate int FpuCompareBranchEmitter(X64Emitter x);

        private static readonly FpuCompareBranchEmitter[] FpuCompareBranchEmitters =
        {
            static x => x.JeRel32Placeholder(),
            static x => x.JbeRel32Placeholder(),
            static x => x.JbRel32Placeholder()
        };

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFpuCompareSetC(X64Emitter x, X64RegPlan p, ref R5900.ICacheEntry op, FpuCompareOp cmp)
        {
            if (p.CompileMode == X86CompileMode.Chain && NativeVu0PackedClampConstants != 0)
            {
                // Both operands are finite: never unordered, so the condition is the flag.
                EmitLoadFpuCompareOperand(x, p, op.Fs, 0);
                EmitLoadFpuCompareOperand(x, p, op.Ft, 1);
                x.Mov32(p.T0, p.FCrBase, p.FcrOffsetFromBase(FcrOff(31)));
                x.And32Imm(p.T0, unchecked((int)~FpuFlagC));
                x.Lea32(p.T1, p.T0, unchecked((int)FpuFlagC));
                x.Ucomiss(0, 1);
                x.Cmovcc32RegReg(cmp == FpuCompareOp.Equal ? (byte)0x44 : cmp == FpuCompareOp.LessEqual ? (byte)0x46 : (byte)0x42, p.T0, p.T1);
                x.MovMem32(p.FCrBase, p.FcrOffsetFromBase(FcrOff(31)), p.T0);
                return;
            }
            EmitLoadFpuDoubleToXmmFastFinite(x, p, op.Fs, p.T0, 0);
            EmitLoadFpuDoubleToXmmFastFinite(x, p, op.Ft, p.T1, 1);
            x.Ucomiss(0, 1);

            // Interpreter uses normal C# float comparisons after FpuDouble normalization.
            // For NaN/unordered, ==, < and <= are all false.  UCOMISS sets PF=1 for
            // unordered, while JE/JB/JBE can otherwise observe ZF/CF and falsely set C.
            int unorderedFalse = x.JpRel32Placeholder();
            int compareIndex = (int)cmp;
            if ((uint)compareIndex >= (uint)FpuCompareBranchEmitters.Length)
                compareIndex = (int)FpuCompareOp.LessThan;
            int setTrue = FpuCompareBranchEmitters[compareIndex](x);

            x.PatchRel32(unorderedFalse, x.Position);
            ClearFcr31(x, p, FpuFlagC);
            int done = x.JmpRel32Placeholder();

            x.PatchRel32(setTrue, x.Position);
            OrFcr31(x, p, FpuFlagC);

            x.PatchRel32(done, x.Position);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void OrFcr31(X64Emitter x, X64RegPlan p, uint mask)
        {
            // Single emitted RMW instruction; preserves p.T0/p.T1/p.T2 result temps.
            x.OrMem32Imm32(p.FCrBase, p.FcrOffsetFromBase(FcrOff(31)), unchecked((int)mask));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void ClearFcr31(X64Emitter x, X64RegPlan p, uint mask)
        {
            // Single emitted RMW instruction; preserves p.T0/p.T1/p.T2 result temps.
            x.AndMem32Imm32(p.FCrBase, p.FcrOffsetFromBase(FcrOff(31)), unchecked((int)~mask));
        }


    }
}
    }
}
