using PX86;
using System;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;
using L = global::PX86.MicroLowerAsm.OpIndexes;

namespace PX86.PS2Emulator.VU.VU0
{
    // smartV2 (vu0 mode 3) lower-half emitters: VU1 smartV2's forms on VU0's semantics.
    // Where VU0 differs it follows VU0's CD recompiler exactly: the 11-bit data address
    // with the VU1 register window at bit 10, ILW's last-enabled lane, --VI00 addressing
    // qword 0, and XGKICK as a no-op (VU0 has no PATH1).
    public static unsafe partial class VU0_V2
    {
        // A lower NOP decodes to a negative index, exactly as the interpreter sees it.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool SupportsLower(int op) => op < 0 || op is
            L.ASM_LOWER_IADD or L.ASM_LOWER_IADDI or L.ASM_LOWER_IADDIU or
            L.ASM_LOWER_ISUB or L.ASM_LOWER_ISUBIU or L.ASM_LOWER_IAND or L.ASM_LOWER_IOR or
            L.ASM_LOWER_MOVE or L.ASM_LOWER_MR32 or L.ASM_LOWER_MFIR or L.ASM_LOWER_MTIR or
            L.ASM_LOWER_B or L.ASM_LOWER_BAL or L.ASM_LOWER_JR or L.ASM_LOWER_JALR or
            L.ASM_LOWER_IBEQ or L.ASM_LOWER_IBNE or L.ASM_LOWER_IBGEZ or L.ASM_LOWER_IBGTZ or
            L.ASM_LOWER_IBLEZ or L.ASM_LOWER_IBLTZ or L.ASM_LOWER_XTOP or L.ASM_LOWER_XITOP or
            L.ASM_LOWER_ILW or L.ASM_LOWER_ILWR or L.ASM_LOWER_ISW or L.ASM_LOWER_ISWR or
            L.ASM_LOWER_LQ or L.ASM_LOWER_LQD or L.ASM_LOWER_LQI or
            L.ASM_LOWER_SQ or L.ASM_LOWER_SQD or L.ASM_LOWER_SQI or
            L.ASM_LOWER_RGET or L.ASM_LOWER_RINIT or L.ASM_LOWER_RNEXT or L.ASM_LOWER_RXOR or
            L.ASM_LOWER_DIV or L.ASM_LOWER_SQRT or L.ASM_LOWER_RSQRT or
            L.ASM_LOWER_WAITQ or L.ASM_LOWER_WAITP or L.ASM_LOWER_MFP or
            L.ASM_LOWER_XGKICK or
            (>= L.ASM_LOWER_EATAN and <= L.ASM_LOWER_ESUM) or
            (>= L.ASM_LOWER_FCAND and <= L.ASM_LOWER_FSSET);

        // Which VF register the lower half writes, via the interpreter's own table.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static int LowerTarget(in VU0.VU_ICacheEntry p)
        {
            VU0.VU_ICacheEntry local = p;
            return VU0.LowerVectorWrite(p.LowerIndex, ref local);
        }

        private static bool LowerHasNonVectorSideEffect(int op) => VU0.LowerHasNonVectorSideEffect(op);
        private static bool LowerWritesClip(int op) => VU0.LowerWritesClip(op);
        private static bool LowerReadsClip(int op) => VU0.LowerReadsClip(op);
        private static bool LowerWritesQ(int op) => VU0.LowerWritesQ(op);
        private static bool LowerWritesP(int op) => VU0.LowerWritesP(op);

        // Ops whose source operand comes out of a VF register. Their pair snapshots that
        // register before the upper half runs, so a lower op that reads what the upper
        // half is writing this cycle still sees the value from the cycle before.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool LowerReadsFsSource(int op) => op is
            L.ASM_LOWER_DIV or L.ASM_LOWER_RSQRT or
            L.ASM_LOWER_MOVE or L.ASM_LOWER_MR32 or L.ASM_LOWER_MTIR or
            L.ASM_LOWER_RINIT or L.ASM_LOWER_RXOR or
            L.ASM_LOWER_SQ or L.ASM_LOWER_SQD or L.ASM_LOWER_SQI or
            (>= L.ASM_LOWER_EATAN and <= L.ASM_LOWER_ESUM);

        // DIV and RSQRT take a second, scalar operand out of FT; SQRT reads only FT.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool LowerReadsFt(int op) =>
            op is L.ASM_LOWER_DIV or L.ASM_LOWER_RSQRT or L.ASM_LOWER_SQRT;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void LoadLowerFsVector(X64Emitter x, byte xmm, in VU0.VU_ICacheEntry p, bool snapshotFs)
        {
            if (snapshotFs) x.MovdquLoad(xmm, X64Reg.RSP, Reg.ScratchVf);
            else LoadVf(x, xmm, p.L_FS);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void LoadLowerFsScalar(X64Emitter x, X64Reg target, in VU0.VU_ICacheEntry p, bool snapshotFs)
        {
            if (snapshotFs) x.Mov32(target, X64Reg.RSP, Reg.ScratchVf + p.L_FSF * 4);
            else if (_smartVfCache[p.L_FS] >= 0) x.Pextrd(target, (byte)_smartVfCache[p.L_FS], (byte)p.L_FSF);
            else x.Mov32(target, Reg.Vu, Vu.VF + p.L_FS * 16 + p.L_FSF * 4);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void LoadLowerFsScalarXmm(X64Emitter x, byte xmm, in VU0.VU_ICacheEntry p, bool snapshotFs)
        {
            if (snapshotFs) x.MovdXmmFromMem32(xmm, X64Reg.RSP, Reg.ScratchVf + p.L_FSF * 4);
            else if (_smartVfCache[p.L_FS] >= 0) x.Insertps(xmm, (byte)_smartVfCache[p.L_FS], (byte)((p.L_FSF << 6) | 0x0E));
            else x.MovdXmmFromMem32(xmm, Reg.Vu, Vu.VF + p.L_FS * 16 + p.L_FSF * 4);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void LoadLowerFtScalarXmm(X64Emitter x, byte xmm, in VU0.VU_ICacheEntry p, bool snapshotFt)
        {
            if (snapshotFt) x.MovdXmmFromMem32(xmm, X64Reg.RSP, Reg.ScratchFt);
            else if (_smartVfCache[p.L_FT] >= 0) x.Insertps(xmm, (byte)_smartVfCache[p.L_FT], (byte)((p.L_FTF << 6) | 0x0E));
            else x.MovdXmmFromMem32(xmm, Reg.Vu, Vu.VF + p.L_FT * 16 + p.L_FTF * 4);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool EmitLower(X64Emitter x, in VU0.VU_ICacheEntry p, int index,
            bool suppressVector, bool snapshotFs, bool snapshotFt)
        {
            if (suppressVector && p.LowerIndex is not (L.ASM_LOWER_LQD or L.ASM_LOWER_LQI or L.ASM_LOWER_RNEXT))
                return true;

            if (p.LowerIndex < 0)
                return true;

            switch (p.LowerIndex)
            {
                case L.ASM_LOWER_DIV: case L.ASM_LOWER_SQRT: case L.ASM_LOWER_RSQRT:
                    EmitQ(x, in p, snapshotFs, snapshotFt);
                    return true;

                // Both waits are satisfied by the interlock the pair already ran.
                case L.ASM_LOWER_WAITQ: case L.ASM_LOWER_WAITP:
                    return true;

                case >= L.ASM_LOWER_EATAN and <= L.ASM_LOWER_ESUM:
                    EmitP(x, in p, snapshotFs);
                    return true;

                case >= L.ASM_LOWER_FCAND and <= L.ASM_LOWER_FSSET:
                    EmitFlagInstruction(x, in p);
                    return true;

                case L.ASM_LOWER_ILW: case L.ASM_LOWER_ILWR:
                case L.ASM_LOWER_ISW: case L.ASM_LOWER_ISWR:
                case L.ASM_LOWER_LQ: case L.ASM_LOWER_LQD: case L.ASM_LOWER_LQI:
                case L.ASM_LOWER_SQ: case L.ASM_LOWER_SQD: case L.ASM_LOWER_SQI:
                    EmitMemory(x, in p, suppressVector, snapshotFs);
                    return true;

                case L.ASM_LOWER_RGET: case L.ASM_LOWER_RINIT:
                case L.ASM_LOWER_RNEXT: case L.ASM_LOWER_RXOR:
                    EmitRandom(x, in p, suppressVector, snapshotFs);
                    return true;

                case L.ASM_LOWER_MFP:
                    if (p.L_FT == 0 || p.L_DEST == 0) return true;
                    // A result still in the EFU pipe is not visible yet: the reader
                    // takes the value P held before that operation started.
                    x.MovdXmmFromMem32(0, Reg.Vu, Vu.P);
                    x.CmpMem32Imm8(Reg.State, St.PBusy, 0);
                    int settled = x.JleRel32Placeholder();
                    x.MovdXmmFromMem32(0, Reg.State, St.PreviousP);
                    x.PatchRel32(settled, x.Position);
                    x.Pshufd(0, 0, 0);
                    StoreVector(x, p.L_FT, p.L_DEST);
                    return true;

                case L.ASM_LOWER_IADD: case L.ASM_LOWER_ISUB:
                case L.ASM_LOWER_IAND: case L.ASM_LOWER_IOR:
                case L.ASM_LOWER_IADDI: case L.ASM_LOWER_IADDIU: case L.ASM_LOWER_ISUBIU:
                    EmitInteger(x, in p);
                    return true;

                case L.ASM_LOWER_MOVE: case L.ASM_LOWER_MR32:
                    if (p.L_FT == 0 || p.L_DEST == 0) return true;
                    LoadLowerFsVector(x, 0, in p, snapshotFs);
                    if (p.LowerIndex == L.ASM_LOWER_MR32) x.Pshufd(0, 0, 0x39);
                    StoreVector(x, p.L_FT, p.L_DEST);
                    return true;

                case L.ASM_LOWER_MFIR:
                    if (p.L_FT == 0 || p.L_DEST == 0) return true;
                    ReadVI(x, RAX, p.L_IS);
                    x.MovdXmmFromReg32(0, RAX);
                    x.Pshufd(0, 0, 0);
                    StoreVector(x, p.L_FT, p.L_DEST);
                    return true;

                case L.ASM_LOWER_MTIR:
                    if (p.L_IT == 0) return true;
                    EmitBackupVI(x, p.L_IT);
                    LoadLowerFsScalar(x, RAX, in p, snapshotFs);
                    x.MovMem16FromReg16(Reg.Vu, Vu.VI + p.L_IT * 2, RAX);
                    if (p.L_IT == _smartViCache) { x.Code.Add(0x0F); x.Code.Add(0xBF); x.Code.Add(0xF8); } // movsx edi, ax
                    return true;

                case L.ASM_LOWER_XGKICK:
                    // VU0 has no PATH1/GIF transfer path, so hardware treats XGKICK as a
                    // no-op -- the same as the interpreter's LOWER_XGKICK.
                    return true;

                case L.ASM_LOWER_XTOP: case L.ASM_LOWER_XITOP:
                    if (p.L_IT == 0) return true;
                    x.Movzx32FromMem16(RAX, Reg.Vu,
                        p.LowerIndex == L.ASM_LOWER_XTOP ? Vu.TOP : Vu.ITOP);
                    x.MovMem16FromReg16(Reg.Vu, Vu.VI + p.L_IT * 2, RAX);
                    if (p.L_IT == _smartViCache) { x.Code.Add(0x0F); x.Code.Add(0xBF); x.Code.Add(0xF8); } // movsx edi, ax
                    return true;

                default:
                    // Branches are emitted by EmitSmartPair itself; nothing else is left.
                    return false;
            }
        }

        // ------------------------------------------------------------------
        //  FDIV (Q pipeline)
        // ------------------------------------------------------------------
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool LowerOperandInRange(in VU0.VU_ICacheEntry p, int reg, bool snapshot)
        {
            if (((_smartClampedVf >> reg) & 1) == 0)
                return false;
            return snapshot || reg == 0 || UpperTarget(in p) != reg;
        }

        private static void EmitQ(X64Emitter x, in VU0.VU_ICacheEntry p, bool snapshotFs, bool snapshotFt)
        {
            bool sqrt = p.LowerIndex == L.ASM_LOWER_SQRT;
            bool rsqrt = p.LowerIndex == L.ASM_LOWER_RSQRT;

            LoadLowerFsScalarXmm(x, 0, in p, snapshotFs);
            LoadLowerFtScalarXmm(x, 1, in p, snapshotFt);
            // An operand known in range at this pair (read before the upper half's
            // write: a snapshot, or a register it leaves alone) needs no clamp.
            if (!LowerOperandInRange(in p, p.L_FS, snapshotFs)) ClampVector(x, 0);
            if (!LowerOperandInRange(in p, p.L_FT, snapshotFt)) ClampVector(x, 1);

            x.Mov32(R8, Reg.Vu, Vu.STATUS);
            x.And32Imm(R8, ~0x30);
            x.MovdReg32FromXmm(RDX, 1);

            Span<int> done = stackalloc int[2];
            int doneCount = 0;
            if (!sqrt)
            {
                // A zero divisor produces the largest representable value with the
                // sign of the quotient, and raises the divide-by-zero or invalid flag.
                // The quotient's sign is only needed on this cold zero-divisor path.
                x.Test32Imm(RDX, 0x7FFFFFFF);
                int nonzero = x.JnzRel32Placeholder();
                x.MovdReg32FromXmm(RCX, 0);
                x.MovReg32Reg32(R9, RCX);
                x.Xor32RegReg(R9, RDX);
                x.And32Imm(R9, unchecked((int)0x80000000));
                if (rsqrt) x.Or32Imm(R8, 0x820);
                x.Test32Imm(RCX, 0x7FFFFFFF);
                int numeratorNonzero = x.JnzRel32Placeholder();
                x.Or32Imm(R8, 0x410);
                if (!rsqrt) x.Or32Imm(R9, 0x7F7FFFFF);
                x.MovdXmmFromReg32(0, R9);
                done[doneCount++] = x.JmpRel32Placeholder();
                x.PatchRel32(numeratorNonzero, x.Position);
                x.Or32Imm(R8, 0x820);
                x.Or32Imm(R9, 0x7F7FFFFF);
                x.MovdXmmFromReg32(0, R9);
                done[doneCount++] = x.JmpRel32Placeholder();
                x.PatchRel32(nonzero, x.Position);
            }

            if (sqrt || rsqrt)
            {
                // Negative zero is not an invalid operand; any other negative is.
                x.Cmp32Imm(RDX, unchecked((int)0x80000000));
                int positive = x.JleRel32Placeholder();
                x.Cmp32Imm(RDX, 0);
                int nonnegative = x.JgeRel32Placeholder();
                x.Or32Imm(R8, 0x410);
                x.PatchRel32(positive, x.Position);
                x.PatchRel32(nonnegative, x.Position);
                x.PslldImm(1, 1);
                x.PsrldImm(1, 1);
                x.Sqrtss(1, 1);
            }

            // In range by construction (MXCSR 0xFFC0): a finite quotient or root of
            // in-range operands, zero divisors handled above.
            if (sqrt) x.MovdquReg(0, 1); else x.Divss(0, 1);
            for (int i = 0; i < doneCount; i++) x.PatchRel32(done[i], x.Position);

            // The result lands in Q only when the pipeline drains, so it is parked
            // here and published by the cycle routine.
            x.MovdReg32FromXmm(RAX, 0);
            x.MovMem32(Reg.State, St.PendingQ, RAX);
            x.MovMem32(Reg.State, St.PendingQStatus, R8);
            x.MovMem32Imm32(Reg.State, St.PendingQValid, 1);
            x.MovMem32Imm32(Reg.State, St.QBusy, rsqrt ? 13 : 7);
        }

        // ------------------------------------------------------------------
        //  EFU (P pipeline)
        // ------------------------------------------------------------------
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitP(X64Emitter x, in VU0.VU_ICacheEntry p, bool snapshotFs)
        {
            int op = p.LowerIndex;
            x.Mov32(RAX, Reg.Vu, Vu.P);
            x.MovMem32(Reg.State, St.PreviousP, RAX);
            LoadLowerFsVector(x, 0, in p, snapshotFs);
            ClampVector(x, 0);

            int latency;
            if (op is L.ASM_LOWER_EATAN or L.ASM_LOWER_EATANxy or L.ASM_LOWER_EATANxz)
            {
                EmitAtan(x, in p);
                latency = 54;
            }
            else if (op == L.ASM_LOWER_ESIN)
            {
                x.Pshufd(0, 0, (byte)(p.L_FSF * 0x55));
                x.MovdquReg(1, 0); x.Mulss(1, 0);
                x.MovdquReg(2, 1); x.Mulss(2, 0);
                x.MovdquReg(3, 0);
                ReadOnlySpan<uint> coefficients =
                [
                    0xBE2AAAA4, // -0.166666567325592
                    0x3C088873, //  0.008333025500178
                    0xB9500D01, // -0.000198074136279
                    0x3638EF1D, //  0.000002601886990
                ];
                for (int term = 0; term < coefficients.Length; term++)
                {
                    if (term != 0) x.Mulss(2, 1);
                    BroadcastBits(x, 4, coefficients[term]);
                    x.MovdquReg(5, 2); x.Mulss(5, 4); x.Addss(3, 5);
                }
                x.MovdquReg(0, 3);
                ClampVector(x, 0);
                latency = 29;
            }
            else if (op == L.ASM_LOWER_EEXP)
            {
                x.Pshufd(0, 0, (byte)(p.L_FSF * 0x55));
                x.MovdquReg(1, 0); x.MovdquReg(2, 0);
                BroadcastBits(x, 4, 0x3E7FFFA8); // 0.249998688697815
                x.Mulss(2, 4);
                BroadcastBits(x, 4, 0x3F800000);
                x.Addss(2, 4);
                ReadOnlySpan<uint> coefficients =
                [
                    0x3D000cf5, // 0.031257584691048
                    0x3B29C0F0, // 0.002591371303424
                    0x392FC900, // 0.000171562001924
                    0x36B67A00, // 0.000005430199963
                    0x353961AC, // 0.000000690600018
                ];
                for (int term = 0; term < coefficients.Length; term++)
                {
                    x.Mulss(1, 0);
                    BroadcastBits(x, 4, coefficients[term]);
                    x.MovdquReg(3, 1); x.Mulss(3, 4); x.Addss(2, 3);
                }
                // The series builds the fourth root of the result; squaring twice and
                // reciprocating is what the hardware does, rounding at each step.
                x.Mulss(2, 2); x.Mulss(2, 2);
                x.MovdquReg(0, 2);
                ClampVector(x, 0);
                BroadcastBits(x, 1, 0x3F800000);
                x.Divss(1, 0);
                x.MovdquReg(0, 1);
                latency = 44;
            }
            else
            {
                bool sum = op is L.ASM_LOWER_ESADD or L.ASM_LOWER_ERSADD or
                    L.ASM_LOWER_ELENG or L.ASM_LOWER_ERLENG or L.ASM_LOWER_ESUM;
                bool root = op is L.ASM_LOWER_ELENG or L.ASM_LOWER_ERLENG or
                    L.ASM_LOWER_ESQRT or L.ASM_LOWER_ERSQRT;
                bool reciprocal = op is L.ASM_LOWER_ERCPR or L.ASM_LOWER_ERSADD or
                    L.ASM_LOWER_ERLENG or L.ASM_LOWER_ERSQRT;

                if (sum)
                {
                    if (op != L.ASM_LOWER_ESUM) x.Mulps(0, 0);
                    int lanes = op == L.ASM_LOWER_ESUM ? 4 : 3;
                    for (int lane = 1; lane < lanes; lane++)
                    {
                        x.Pshufd(1, 0, (byte)(lane * 0x55));
                        x.Addss(0, 1);
                    }
                }
                else
                {
                    x.Pshufd(0, 0, (byte)(p.L_FSF * 0x55));
                }

                int negative = -1;
                if (root)
                {
                    x.PxorXmm(1, 1);
                    x.Ucomiss(0, 1);
                    negative = x.JbRel32Placeholder();
                    x.Sqrtss(0, 0);
                }
                if (reciprocal)
                {
                    x.MovdReg32FromXmm(RAX, 0);
                    x.Test32Imm(RAX, 0x7FFFFFFF);
                    int zero = x.JzRel32Placeholder();
                    BroadcastBits(x, 1, 0x3F800000);
                    x.Divss(1, 0);
                    x.MovdquReg(0, 1);
                    x.PatchRel32(zero, x.Position);
                }
                if (negative >= 0) x.PatchRel32(negative, x.Position);

                latency = op switch
                {
                    L.ASM_LOWER_ESADD => 11,
                    L.ASM_LOWER_ERLENG => 24,
                    L.ASM_LOWER_ELENG or L.ASM_LOWER_ERSADD or L.ASM_LOWER_ERSQRT => 18,
                    _ => 12,
                };
            }

            x.MovdReg32FromXmm(RAX, 0);
            x.MovMem32(Reg.Vu, Vu.P, RAX);
            x.MovMem32Imm32(Reg.State, St.PBusy, latency);
        }

        // atan(x) around pi/4, in the coefficient order microVU applies.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitAtan(X64Emitter x, in VU0.VU_ICacheEntry p)
        {
            int zero = -1;
            if (p.LowerIndex == L.ASM_LOWER_EATAN)
            {
                x.Pshufd(0, 0, (byte)(p.L_FSF * 0x55));
                BroadcastBits(x, 1, 0x3F800000);
                x.MovdquReg(2, 0); x.Subss(2, 1); x.Addss(0, 1); x.Divss(2, 0);
            }
            else
            {
                x.MovdReg32FromXmm(RAX, 0);
                x.Test32Imm(RAX, 0x7FFFFFFF);
                zero = x.JzRel32Placeholder();
                x.Pshufd(1, 0, p.LowerIndex == L.ASM_LOWER_EATANxy ? (byte)0x55 : (byte)0xAA);
                x.MovdquReg(2, 1); x.Subss(2, 0); x.Addss(1, 0); x.Divss(2, 1);
            }

            x.MovdquReg(0, 2);
            x.MovdquReg(1, 2);
            BroadcastBits(x, 4, 0x3F7FFFF5);
            x.Mulss(2, 4);
            ReadOnlySpan<uint> coefficients =
            [
                0x3E4C40A6, 0xBE0E6C63, 0x3DC577DF, 0xBEAAA61C,
                0xBD6501C4, 0x3CB31652, 0xBB84D7E7,
            ];
            for (int term = 0; term < coefficients.Length; term++)
            {
                x.Mulss(1, 0); x.Mulss(1, 0);
                BroadcastBits(x, 4, coefficients[term]);
                x.MovdquReg(3, 1); x.Mulss(3, 4); x.Addss(2, 3);
            }
            BroadcastBits(x, 4, 0x3F490FDB); // pi/4
            x.Addss(2, 4);
            x.MovdquReg(0, 2);
            ClampVector(x, 0);

            if (zero >= 0)
            {
                int done = x.JmpRel32Placeholder();
                x.PatchRel32(zero, x.Position);
                x.PxorXmm(0, 0);
                x.PatchRel32(done, x.Position);
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitMemory(X64Emitter x, in VU0.VU_ICacheEntry p, bool suppressVector, bool snapshotFs)
        {
            int op = p.LowerIndex;
            bool vectorStore = op is L.ASM_LOWER_SQ or L.ASM_LOWER_SQD or L.ASM_LOWER_SQI;
            bool pre = op is L.ASM_LOWER_LQD or L.ASM_LOWER_SQD;
            bool post = op is L.ASM_LOWER_LQI or L.ASM_LOWER_SQI;
            bool store = vectorStore || op is L.ASM_LOWER_ISW or L.ASM_LOWER_ISWR;
            bool offsetForm = op is L.ASM_LOWER_LQ or L.ASM_LOWER_SQ or L.ASM_LOWER_ILW or L.ASM_LOWER_ISW;
            int addressReg = vectorStore ? p.L_IT : p.L_IS;

            // Nothing to move at all: no VI step, no memory touched.
            bool ilw = op is L.ASM_LOWER_ILW or L.ASM_LOWER_ILWR;
            bool isw = op is L.ASM_LOWER_ISW or L.ASM_LOWER_ISWR;

            // VI00 is always zero, so an access through it has a compile-time address. A
            // RAM address is [data + constant] with no arithmetic at all; the VU1 window
            // takes the general path below.
            int constQword = (offsetForm ? p.L_IMM11 : 0) & 0x7FF;
            if (addressReg == 0 && (constQword & 0x400) == 0)
            {
                int at = (constQword & 0xFF) << 4;
                if (ilw)
                {
                    if (p.L_IT == 0 || p.L_DEST == 0) return;
                    int lane = ((p.L_DEST & 1) != 0 ? 3 : (p.L_DEST & 2) != 0 ? 2 : (p.L_DEST & 4) != 0 ? 1 : 0);
                    if (p.L_IT == _smartViCache)
                    {
                        // The cached VI is the sign-extended low half: load it that way and
                        // store the half from the register.
                        x.Movsx32FromMem16(Reg.Cache, Reg.Data, at + lane * 4);
                        x.MovMem16FromReg16(Reg.Vu, Vu.VI + p.L_IT * 2, Reg.Cache);
                    }
                    else
                    {
                        x.Mov32(RAX, Reg.Data, at + lane * 4);
                        x.MovMem16FromReg16(Reg.Vu, Vu.VI + p.L_IT * 2, RAX);
                    }
                    return;
                }
                if (isw)
                {
                    if (p.L_IT == 0) x.Xor32RegReg(RAX, RAX);
                    else if (p.L_IT == _smartViCache) x.Movzx32FromReg16(RAX, Reg.Cache);
                    else x.Movzx32FromMem16(RAX, Reg.Vu, Vu.VI + p.L_IT * 2);
                    for (int lane = 0; lane < 4; lane++)
                        if ((p.L_DEST & (8 >> lane)) != 0)
                            x.MovMem32(Reg.Data, at + lane * 4, RAX);
                    return;
                }
                if (vectorStore)
                {
                    if (p.L_DEST == 0)
                        return;
                    if (!snapshotFs && _smartVfCache[p.L_FS] >= 0)
                    {
                        byte cachedFs = (byte)_smartVfCache[p.L_FS];
                        if (p.L_DEST == 15)
                            x.MovdquStore(Reg.Data, at, cachedFs);
                        else
                        {
                            x.MovdquLoad(5, Reg.Data, at);
                            x.Blendps(5, cachedFs, BlendMask(p.L_DEST));
                            x.MovdquStore(Reg.Data, at, 5);
                        }
                        return;
                    }
                    LoadLowerFsVector(x, 0, in p, snapshotFs);
                    StoreVectorAt(x, Reg.Data, at, p.L_DEST);
                    return;
                }
                if (suppressVector || p.L_FT == 0 || p.L_DEST == 0)
                    return;
                if (p.L_DEST == 15 && _smartVfCache[p.L_FT] >= 0)
                    x.MovdquLoad((byte)_smartVfCache[p.L_FT], Reg.Data, at);
                else
                {
                    x.MovdquLoad(0, Reg.Data, at);
                    StoreVector(x, p.L_FT, p.L_DEST);
                }
                return;
            }

            if ((pre || post) && addressReg != 0) EmitBackupVI(x, addressReg);
            bool offsetFolded = false;
            if ((pre || post) && addressReg != 0 && addressReg != _smartViCache)
            {
                // The step is one 16-bit add on the register file and the address a
                // zero-extending load (only its low eleven bits are used): --VI loads
                // after the add, VI++ before it.
                if (pre)
                {
                    x.Add16MemImm(Reg.Vu, Vu.VI + addressReg * 2, -1);
                    x.Movzx32FromMem16(R8, Reg.Vu, Vu.VI + addressReg * 2);
                }
                else
                {
                    x.Movzx32FromMem16(R8, Reg.Vu, Vu.VI + addressReg * 2);
                    x.Add16MemImm(Reg.Vu, Vu.VI + addressReg * 2, 1);
                }
            }
            else if (!pre && !post && offsetForm && p.L_IMM11 != 0 && addressReg != 0 && addressReg == _smartViCache)
            {
                // The cached VI plus the offset in one LEA: the ADD below is folded in.
                x.Lea32(R8, Reg.Cache, p.L_IMM11);
                offsetFolded = true;
            }
            else
            {
                ReadVI(x, R8, addressReg);
                if (pre && addressReg != 0)
                {
                    x.Add32Imm(R8, -1);
                    x.MovMem16FromReg16(Reg.Vu, Vu.VI + addressReg * 2, R8);
                    if (addressReg == _smartViCache) { x.Code.Add(0x41); x.Code.Add(0x0F); x.Code.Add(0xBF); x.Code.Add(0xF8); } // movsx edi, r8w
                }
                if (post && addressReg != 0)
                {
                    x.MovReg32Reg32(RAX, R8);
                    x.Add32Imm(RAX, 1);
                    x.MovMem16FromReg16(Reg.Vu, Vu.VI + addressReg * 2, RAX);
                    if (addressReg == _smartViCache) { x.Code.Add(0x0F); x.Code.Add(0xBF); x.Code.Add(0xF8); } // movsx edi, ax
                }
            }
            if (offsetForm && p.L_IMM11 != 0 && !offsetFolded)
                x.Add32Imm(R8, p.L_IMM11);

            // Bit 10 is the VU1 window; RAM is everything else, 256 qwords mirrored.
            x.Test32Imm(R8, 0x400);
            int toWindow = x.JnzRel32Placeholder();
            x.And32Imm(R8, 0xFF);
            x.Shl32Imm(R8, 4);

            // ---- VU0 RAM: [data + offset + lane] directly -------------------------
            if (ilw)
            {
                if (p.L_IT != 0 && p.L_DEST != 0)
                {
                    int lane = ((p.L_DEST & 1) != 0 ? 3 : (p.L_DEST & 2) != 0 ? 2 : (p.L_DEST & 4) != 0 ? 1 : 0);
                    if (p.L_IT == _smartViCache)
                    {
                        x.Movsx32FromMem16BaseIndexDisp(Reg.Cache, Reg.Data, R8, lane * 4);
                        x.MovMem16FromReg16(Reg.Vu, Vu.VI + p.L_IT * 2, Reg.Cache);
                    }
                    else
                    {
                        x.Mov32BaseIndexDisp(RAX, Reg.Data, R8, lane * 4);
                        x.MovMem16FromReg16(Reg.Vu, Vu.VI + p.L_IT * 2, RAX);
                    }
                }
            }
            else if (isw)
            {
                if (p.L_IT == 0) x.Xor32RegReg(RAX, RAX);
                else if (p.L_IT == _smartViCache) x.Movzx32FromReg16(RAX, Reg.Cache);
                else x.Movzx32FromMem16(RAX, Reg.Vu, Vu.VI + p.L_IT * 2);
                for (int lane = 0; lane < 4; lane++)
                    if ((p.L_DEST & (8 >> lane)) != 0)
                        x.MovMem32BaseIndexDisp(Reg.Data, R8, lane * 4, RAX);
            }
            else if (vectorStore)
            {
                if (p.L_DEST == 15 && !snapshotFs)
                {
                    if (_smartVfCache[p.L_FS] >= 0)
                        x.MovdquStoreBaseIndex(Reg.Data, R8, (byte)_smartVfCache[p.L_FS]);
                    else
                    {
                        LoadLowerFsVector(x, 0, in p, snapshotFs);
                        x.MovdquStoreBaseIndex(Reg.Data, R8, 0);
                    }
                }
                else if (p.L_DEST != 0)
                {
                    // A partial store merges into the qword.
                    byte value = 0;
                    if (!snapshotFs && _smartVfCache[p.L_FS] >= 0)
                        value = (byte)_smartVfCache[p.L_FS];
                    else
                        LoadLowerFsVector(x, 0, in p, snapshotFs);
                    if (p.L_DEST == 15)
                        x.MovdquStoreBaseIndexDisp(Reg.Data, R8, 0, value);
                    else
                    {
                        x.MovdquLoadBaseIndexDisp(5, Reg.Data, R8, 0);
                        x.Blendps(5, value, BlendMask(p.L_DEST));
                        x.MovdquStoreBaseIndexDisp(Reg.Data, R8, 0, 5);
                    }
                }
            }
            else if (!suppressVector && p.L_FT != 0 && p.L_DEST != 0)
            {
                // A full-vector LQ into a VF the run keeps in a register loads straight
                // into it.
                if (p.L_DEST == 15 && _smartVfCache[p.L_FT] >= 0)
                    x.MovdquLoadBaseIndex((byte)_smartVfCache[p.L_FT], Reg.Data, R8);
                else if (p.L_DEST == 15)
                {
                    x.MovdquLoadBaseIndex(0, Reg.Data, R8);
                    x.MovdquStore(Reg.Vu, Vu.VF + p.L_FT * 16, 0);
                }
                else
                {
                    x.MovdquLoadBaseIndexDisp(0, Reg.Data, R8, 0);
                    StoreVector(x, p.L_FT, p.L_DEST);
                }
            }
            int ramDone = x.JmpRel32Placeholder();

            // ---- the VU1 register window ------------------------------------------
            x.PatchRel32(toWindow, x.Position);
            x.And32Imm(R8, 0x3F);
            x.Cmp32Imm(R8, 0x20);
            int toHighWindow = x.JgeRel32Placeholder();

            // VU1 VF[n]: a qword like any other, at VU1's pinned register block.
            x.Shl32Imm(R8, 4);
            x.MovReg64Imm64(RAX, (long)PX86.PS2Emulator.VU.VU1.VU1.NativeRegistersAddress);
            x.Add64RegReg(R8, RAX);
            if (ilw)
            {
                if (p.L_IT != 0 && p.L_DEST != 0)
                {
                    x.Mov32(RAX, R8, ((p.L_DEST & 1) != 0 ? 3 : (p.L_DEST & 2) != 0 ? 2 : (p.L_DEST & 4) != 0 ? 1 : 0) * 4);
                    x.MovMem16FromReg16(Reg.Vu, Vu.VI + p.L_IT * 2, RAX);
                    if (p.L_IT == _smartViCache) { x.Code.Add(0x0F); x.Code.Add(0xBF); x.Code.Add(0xF8); } // movsx edi, ax
                }
            }
            else if (isw)
            {
                if (p.L_IT == 0) x.Xor32RegReg(RAX, RAX);
                else if (p.L_IT == _smartViCache) x.Movzx32FromReg16(RAX, Reg.Cache);
                else x.Movzx32FromMem16(RAX, Reg.Vu, Vu.VI + p.L_IT * 2);
                for (int lane = 0; lane < 4; lane++)
                    if ((p.L_DEST & (8 >> lane)) != 0)
                        x.MovMem32(R8, lane * 4, RAX);
            }
            else if (vectorStore)
            {
                LoadLowerFsVector(x, 0, in p, snapshotFs);
                StoreVectorAt(x, R8, 0, p.L_DEST);
            }
            else if (!suppressVector && p.L_FT != 0 && p.L_DEST != 0)
            {
                x.MovdquLoad(0, R8, 0);
                StoreVector(x, p.L_FT, p.L_DEST);
            }
            int vfWindowDone = x.JmpRel32Placeholder();

            // VU1 VI[n] (n = wq - 0x20) in the low halfword of lane x, and the control
            // range above it. VU1's VI file starts at byte 512 of its register block and
            // each entry is a halfword, so the address is a plain 16-bit access.
            x.PatchRel32(toHighWindow, x.Position);
            if (store)
            {
                // Only lane x reaches a VI, and qword 0x420 (VU1's VI0) is not writable,
                // matching the interpreter.
                if ((p.L_DEST & 0x8) != 0)
                {
                    x.Cmp32Imm(R8, 0x30);
                    int outOfRange = x.JgeRel32Placeholder();
                    x.Cmp32Imm(R8, 0x20);
                    int isVi0 = x.JzRel32Placeholder();
                    if (vectorStore)
                    {
                        LoadLowerFsVector(x, 0, in p, snapshotFs);
                        x.MovdReg32FromXmm(RCX, 0);
                    }
                    else
                    {
                        ReadVI(x, RCX, p.L_IT);
                    }
                    x.Add32Imm(R8, -0x20);
                    x.Shl32Imm(R8, 1);
                    x.MovReg64Imm64(RAX, (long)PX86.PS2Emulator.VU.VU1.VU1.NativeRegistersAddress + 512);
                    x.Add64RegReg(R8, RAX);
                    x.MovMem16FromReg16(R8, 0, RCX);
                    x.PatchRel32(outOfRange, x.Position);
                    x.PatchRel32(isVi0, x.Position);
                }
            }
            else
            {
                x.Xor32RegReg(RCX, RCX);
                x.Cmp32Imm(R8, 0x30);
                int readsZero = x.JgeRel32Placeholder();
                x.Add32Imm(R8, -0x20);
                x.Shl32Imm(R8, 1);
                x.MovReg64Imm64(RAX, (long)PX86.PS2Emulator.VU.VU1.VU1.NativeRegistersAddress + 512);
                x.Add64RegReg(R8, RAX);
                x.Movzx32FromMem16(RCX, R8, 0);
                x.PatchRel32(readsZero, x.Position);

                if (ilw)
                {
                    if (p.L_IT != 0 && p.L_DEST != 0)
                    {
                        x.MovMem16FromReg16(Reg.Vu, Vu.VI + p.L_IT * 2, RCX);
                        if (p.L_IT == _smartViCache) { x.Code.Add(0x0F); x.Code.Add(0xBF); x.Code.Add(0xF9); } // movsx edi, cx
                    }
                }
                else if (!suppressVector && p.L_FT != 0 && p.L_DEST != 0)
                {
                    // x takes the halfword, the other lanes read as zero.
                    x.MovdXmmFromReg32(0, RCX);
                    StoreVector(x, p.L_FT, p.L_DEST);
                }
            }

            x.PatchRel32(ramDone, x.Position);
            x.PatchRel32(vfWindowDone, x.Position);
        }

        // ------------------------------------------------------------------
        //  R register (23-bit LFSR)
        // ------------------------------------------------------------------
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitRandom(X64Emitter x, in VU0.VU_ICacheEntry p, bool suppressVector, bool snapshotFs)
        {
            if (p.LowerIndex is L.ASM_LOWER_RINIT or L.ASM_LOWER_RXOR)
            {
                LoadLowerFsScalar(x, RAX, in p, snapshotFs);
                if (p.LowerIndex == L.ASM_LOWER_RXOR)
                {
                    x.Mov32(RCX, Reg.Vu, Vu.R);
                    x.Xor32RegReg(RAX, RCX);
                }
                x.And32Imm(RAX, 0x7FFFFF);
                x.Or32Imm(RAX, 0x3F800000);
                x.MovMem32(Reg.Vu, Vu.R, RAX);
                return;
            }

            if (p.L_FT == 0) return;
            x.Mov32(RAX, Reg.Vu, Vu.R);
            if (p.LowerIndex == L.ASM_LOWER_RNEXT)
            {
                x.MovReg32Reg32(RCX, RAX); x.Shr32Imm(RCX, 4);
                x.MovReg32Reg32(RDX, RAX); x.Shr32Imm(RDX, 22);
                x.Xor32RegReg(RCX, RDX); x.And32Imm(RCX, 1);
                x.Shl32Imm(RAX, 1); x.Or32RegReg(RAX, RCX);
                x.And32Imm(RAX, 0x7FFFFF); x.Or32Imm(RAX, 0x3F800000);
                x.MovMem32(Reg.Vu, Vu.R, RAX);
            }
            if (suppressVector || p.L_DEST == 0) return;
            x.MovdXmmFromReg32(0, RAX);
            x.Pshufd(0, 0, 0);
            StoreVector(x, p.L_FT, p.L_DEST);
        }

        // ------------------------------------------------------------------
        //  Flag instructions
        // ------------------------------------------------------------------
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitFlagInstruction(X64Emitter x, in VU0.VU_ICacheEntry p)
        {
            int op = p.LowerIndex;

            if (op == L.ASM_LOWER_FCSET)
            {
                x.MovReg32Imm32(R8, p.L_IMM24);
                if (_smartSkipClipRing) x.MovMem32(Reg.Vu, Vu.CLIP, R8);
                else PublishClip(x);
                return;
            }

            if (op == L.ASM_LOWER_FSSET)
            {
                // Only the sticky half is writable; the live conditions are not.
                x.Mov32(RDX, Reg.Vu, Vu.STATUS);
                x.And32Imm(RDX, 0x3F);
                x.Or32Imm(RDX, p.L_IMM12 & 0xFC0);
                x.MovMem32(Reg.Vu, Vu.STATUS, RDX);
                x.Mov64(RAX, Reg.Vu, Vu.FlagCycle);
                x.Add64Imm(RAX, 4);
                // The upper half of this same pair may have already queued a slot for
                // this cycle; overwrite that one rather than queueing a second.
                x.Mov32(R9, Reg.Vu, Vu.NextFlagWrite);
                x.Add32Imm(R9, 3);
                x.And32Imm(R9, 3);
                x.Mov64BaseIndexScale8Disp32(RCX, Reg.Vu, R9, Vu.FlagReady);
                x.Cmp64RegReg(RAX, RCX);
                int newSlot = x.JnzRel32Placeholder();
                x.MovMem32BaseIndexScale4Disp32(Reg.Vu, R9, Vu.StatusPipe, RDX);
                int done = x.JmpRel32Placeholder();
                x.PatchRel32(newSlot, x.Position);
                x.Add32Imm(R9, 1); x.And32Imm(R9, 3);
                // A genuinely new slot evicts an entry, so capture it. RDX (STATUS)
                // survives; RAX held FlagCycle + 4 for the test above, so reload it.
                FoldEvictedFlagSlot(x, R9);
                x.Mov32(R8, Reg.Vu, Vu.MAC);
                x.MovMem32BaseIndexScale4Disp32(Reg.Vu, R9, Vu.MacPipe, R8);
                x.MovMem32BaseIndexScale4Disp32(Reg.Vu, R9, Vu.StatusPipe, RDX);
                x.Mov64(RAX, Reg.Vu, Vu.FlagCycle);
                x.Add64Imm(RAX, 4);
                x.MovMem64BaseIndexScale8Disp32(Reg.Vu, R9, Vu.FlagReady, RAX);
                x.Add32Imm(R9, 1); x.And32Imm(R9, 3);
                x.MovMem32(Reg.Vu, Vu.NextFlagWrite, R9);
                x.PatchRel32(done, x.Position);
                return;
            }

            int target = op is L.ASM_LOWER_FCAND or L.ASM_LOWER_FCEQ or L.ASM_LOWER_FCOR ? 1 : p.L_IT;
            if (target == 0) return;

            if (op <= L.ASM_LOWER_FCOR)
            {
                ReadVisibleFlag(x, Vu.ClipPipe, Vu.ClipReady, Vu.CommittedClip, Vu.CommittedClipReady);
                x.And32Imm(RAX, 0xFFFFFF);
                switch (op)
                {
                    case L.ASM_LOWER_FCGET:
                        x.And32Imm(RAX, 0xFFF);
                        break;
                    case L.ASM_LOWER_FCAND:
                        x.Test32Imm(RAX, p.L_IMM24);
                        x.SetccReg8(0x95, RAX); x.Movzx32FromReg8(RAX, RAX);
                        break;
                    case L.ASM_LOWER_FCEQ:
                        x.Cmp32Imm(RAX, p.L_IMM24);
                        x.SetccReg8(0x94, RAX); x.Movzx32FromReg8(RAX, RAX);
                        break;
                    case L.ASM_LOWER_FCOR:
                        x.Or32Imm(RAX, p.L_IMM24);
                        x.Cmp32Imm(RAX, 0xFFFFFF);
                        x.SetccReg8(0x94, RAX); x.Movzx32FromReg8(RAX, RAX);
                        break;
                }
            }
            else if (op <= L.ASM_LOWER_FMOR)
            {
                ReadVisibleFlag(x, Vu.MacPipe, Vu.FlagReady, Vu.CommittedMac, Vu.CommittedFlagReady);
                if (op != L.ASM_LOWER_FMEQ && p.L_IS != 0 && p.L_IS != _smartViCache)
                {
                    // Only the low 16 bits are stored, so a 16-bit AND/OR on the register
                    // file is the whole op -- in place when VIt is VIs.
                    byte form = op == L.ASM_LOWER_FMAND ? (byte)0x21 : (byte)0x09;
                    if (target == p.L_IS && target != _smartViCache)
                    {
                        x.Alu16MemReg(form, Reg.Vu, Vu.VI + target * 2, RAX);
                        return;
                    }
                    x.Alu16RegMem((byte)(form + 2), RAX, Reg.Vu, Vu.VI + p.L_IS * 2);
                    x.MovMem16FromReg16(Reg.Vu, Vu.VI + target * 2, RAX);
                    if (target == _smartViCache) { x.Code.Add(0x0F); x.Code.Add(0xBF); x.Code.Add(0xF8); } // movsx edi, ax
                    return;
                }
                x.And32Imm(RAX, 0xFFFF);
                ReadVI(x, RCX, p.L_IS);
                x.And32Imm(RCX, 0xFFFF);
                if (op == L.ASM_LOWER_FMAND) x.And32RegReg(RAX, RCX);
                else if (op == L.ASM_LOWER_FMOR) x.Or32RegReg(RAX, RCX);
                else { x.Cmp32RegReg(RAX, RCX); x.SetccReg8(0x94, RAX); x.Movzx32FromReg8(RAX, RAX); }
            }
            else
            {
                ReadVisibleFlag(x, Vu.StatusPipe, Vu.FlagReady, Vu.CommittedStatus, Vu.CommittedFlagReady);
                x.And32Imm(RAX, 0xFFF);
                if (op == L.ASM_LOWER_FSAND) x.And32Imm(RAX, p.L_IMM12 & 0xFFF);
                else if (op == L.ASM_LOWER_FSOR) x.Or32Imm(RAX, p.L_IMM12 & 0xFFF);
                else { x.Cmp32Imm(RAX, p.L_IMM12 & 0xFFF); x.SetccReg8(0x94, RAX); x.Movzx32FromReg8(RAX, RAX); }
            }

            x.MovMem16FromReg16(Reg.Vu, Vu.VI + target * 2, RAX);
            if (target == _smartViCache) { x.Code.Add(0x0F); x.Code.Add(0xBF); x.Code.Add(0xF8); } // movsx edi, ax
        }

        // Picks the newest flag-pipe entry that has actually reached its ready cycle,
        // falling back to the last committed value when all four are still in flight.
        // VU0's committed values live in its register file.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void ReadVisibleFlag(X64Emitter x, int values, int ready, int committed,
            int committedReady)
        {
            x.Mov32(RAX, Reg.Vu, committed);
            x.Mov64(RCX, Reg.Vu, committedReady);
            x.Mov64(RDX, Reg.Vu, Vu.FlagCycle);
            for (int slot = 0; slot < 4; slot++)
            {
                x.Mov64(R8, Reg.Vu, ready + slot * 8);
                x.Cmp64RegReg(R8, RDX);
                int future = x.JgRel32Placeholder();
                x.Cmp64RegReg(R8, RCX);
                int older = x.JlRel32Placeholder();
                x.MovReg64Reg64(RCX, R8);
                x.Mov32(RAX, Reg.Vu, values + slot * 4);
                x.PatchRel32(future, x.Position);
                x.PatchRel32(older, x.Position);
            }
        }

        // ------------------------------------------------------------------
        //  Integer unit
        // ------------------------------------------------------------------
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void ReadVI(X64Emitter x, X64Reg dst, int reg)
        {
            if (reg == 0) x.Xor32RegReg(dst, dst);
            // One hot VI, sign-extended, lives in RDI for the whole run.
            else if (reg == _smartViCache) x.MovReg32Reg32(dst, Reg.Cache);
            else x.Movsx32FromMem16(dst, Reg.Vu, Vu.VI + reg * 2);
        }

        // An integer result is not visible to a branch for two cycles; the branch reads
        // this backup instead of the register it just wrote.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitBackupVI(X64Emitter x, int reg)
        {
            if (_smartSkipViBackup)
                return;
            if (_smartV2BackupDirect)
            {
                // Only the branch right after reads it, and its window is known when
                // compiling -- save the old value, nothing else.
                ReadVI(x, RAX, reg);
                x.MovMem32(Reg.State, St.VIOldValue, RAX);
                return;
            }
            // RCX = now. Still live (now < expire) for this same register: keep the value
            // it already holds. Otherwise back up the current value. Either way the window
            // restarts: expire = now + 2.
            x.Mov64(RCX, Reg.State, St.SmartEventLimit);
            x.Sub64RegReg(RCX, R10);
            if (_smartPairStall != 0) x.Add64Imm(RCX, _smartPairStall);
            x.Cmp64(RCX, Reg.State, St.SmartViExpire);
            int smartExpired = x.JaeRel32Placeholder();
            x.CmpMem32Imm8(Reg.State, St.VIRegNumber, (sbyte)reg);
            int smartSame = x.JzRel32Placeholder();
            x.PatchRel32(smartExpired, x.Position);
            ReadVI(x, RAX, reg);
            x.MovMem32(Reg.State, St.VIOldValue, RAX);
            x.MovMem32Imm32(Reg.State, St.VIRegNumber, reg);
            x.PatchRel32(smartSame, x.Position);
            x.Add64Imm(RCX, 2);
            x.MovMem64(Reg.State, St.SmartViExpire, RCX);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitInteger(X64Emitter x, in VU0.VU_ICacheEntry p)
        {
            bool immediate = p.LowerIndex is L.ASM_LOWER_IADDI or L.ASM_LOWER_IADDIU or L.ASM_LOWER_ISUBIU;
            int target = immediate ? p.L_IT : p.L_ID;
            if (target == 0) return;

            EmitBackupVI(x, target);
            if (!immediate && (p.L_IS == 0 || p.L_IT == 0))
            {
                // One operand is VI0: IADD/IOR give the other register, ISUB gives it (or its
                // negation when VI0 is the minuend), IAND gives zero.
                int other = p.L_IS == 0 ? p.L_IT : p.L_IS;
                if (p.LowerIndex == L.ASM_LOWER_IAND)
                    x.Xor32RegReg(RAX, RAX);
                else
                {
                    ReadVI(x, RAX, other);
                    if (p.LowerIndex == L.ASM_LOWER_ISUB && p.L_IS == 0)
                        x.Neg32(RAX);
                }
                x.MovMem16FromReg16(Reg.Vu, Vu.VI + target * 2, RAX);
                if (target == _smartViCache) { x.Code.Add(0x0F); x.Code.Add(0xBF); x.Code.Add(0xF8); } // movsx edi, ax
                return;
            }
            if (immediate && p.L_IS == target && target != _smartViCache)
            {
                // VI += imm on itself: one 16-bit add in memory (wraps exactly as the
                // 16-bit store of the 32-bit sum did).
                int add = p.LowerIndex == L.ASM_LOWER_IADDI ? p.L_IMM5 : p.L_IMM15;
                x.Add16MemImm(Reg.Vu, Vu.VI + target * 2, p.LowerIndex == L.ASM_LOWER_ISUBIU ? -add : add);
                return;
            }
            if (immediate && p.L_IS == 0)
            {
                // VI00 + imm: a constant -- one 16-bit store (and the cached copy).
                int imm = p.LowerIndex == L.ASM_LOWER_IADDI ? p.L_IMM5 : p.L_IMM15;
                int value = p.LowerIndex == L.ASM_LOWER_ISUBIU ? -imm : imm;
                x.MovMem16Imm16(Reg.Vu, Vu.VI + target * 2, value);
                if (target == _smartViCache)
                    x.MovReg32Imm32(Reg.Cache, (short)value);
                return;
            }
            if (!immediate)
            {
                // 16-bit ALU straight on the register file: the result is stored as 16 bits
                // either way, so the 16-bit operation is the same value.
                byte memForm = p.LowerIndex switch
                {
                    L.ASM_LOWER_IADD => 0x01,
                    L.ASM_LOWER_ISUB => 0x29,
                    L.ASM_LOWER_IAND => 0x21,
                    _ => 0x09,
                };
                if (target != _smartViCache &&
                    (target == p.L_IS || (target == p.L_IT && p.LowerIndex != L.ASM_LOWER_ISUB)))
                {
                    // VI op= other: one read, one read-modify-write.
                    ReadVI(x, RAX, target == p.L_IS ? p.L_IT : p.L_IS);
                    x.Alu16MemReg(memForm, Reg.Vu, Vu.VI + target * 2, RAX);
                    return;
                }
                if (p.L_IT != 0 && p.L_IT != _smartViCache)
                {
                    ReadVI(x, RAX, p.L_IS);
                    x.Alu16RegMem((byte)(memForm + 2), RAX, Reg.Vu, Vu.VI + p.L_IT * 2);
                    x.MovMem16FromReg16(Reg.Vu, Vu.VI + target * 2, RAX);
                    if (target == _smartViCache) { x.Code.Add(0x0F); x.Code.Add(0xBF); x.Code.Add(0xF8); } // movsx edi, ax
                    return;
                }
            }
            ReadVI(x, RAX, p.L_IS);
            if (immediate)
            {
                int imm = p.LowerIndex == L.ASM_LOWER_IADDI ? p.L_IMM5 : p.L_IMM15;
                x.Add32Imm(RAX, p.LowerIndex == L.ASM_LOWER_ISUBIU ? -imm : imm);
            }
            else
            {
                ReadVI(x, RCX, p.L_IT);
                switch (p.LowerIndex)
                {
                    case L.ASM_LOWER_IADD: x.Add32RegReg(RAX, RCX); break;
                    case L.ASM_LOWER_ISUB: x.Sub32RegReg(RAX, RCX); break;
                    case L.ASM_LOWER_IAND: x.And32RegReg(RAX, RCX); break;
                    case L.ASM_LOWER_IOR: x.Or32RegReg(RAX, RCX); break;
                }
            }
            x.MovMem16FromReg16(Reg.Vu, Vu.VI + target * 2, RAX);
            if (target == _smartViCache) { x.Code.Add(0x0F); x.Code.Add(0xBF); x.Code.Add(0xF8); } // movsx edi, ax
        }

        // ------------------------------------------------------------------
        //  Branches
        // ------------------------------------------------------------------
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void ReadBranchVI(X64Emitter x, X64Reg dst, int reg)
        {
            ReadVI(x, dst, reg);
            if (reg == 0) return;
            // Reached only from the pair before it, which does not back this register up:
            // nothing can be in the backup for it.
            if (_smartBranchBackupReg != -2 && _smartBranchBackupReg != reg)
                return;
            // The window is known when compiling (see EmitBackupVI): the saved old value,
            // or the register itself, outright.
            if (_smartV2BranchDirect != 0 && _smartBranchBackupReg == reg)
            {
                if (_smartV2BranchDirect == 1)
                    x.Mov32(dst, Reg.State, St.VIOldValue);
                return;
            }
            // Live while now < SmartViExpire. R11/RDX only: the first operand of a
            // two-register branch is already sitting in RAX.
            x.Mov64(R11, Reg.State, St.SmartEventLimit);
            x.Sub64RegReg(R11, R10);
            if (_smartPairStall != 0) x.Add64Imm(R11, _smartPairStall);
            x.Cmp64(R11, Reg.State, St.SmartViExpire);
            int smartExpired = x.JaeRel32Placeholder();
            x.CmpMem32Imm8(Reg.State, St.VIRegNumber, (sbyte)reg);
            int smartDifferent = x.JnzRel32Placeholder();
            x.Mov32(dst, Reg.State, St.VIOldValue);
            x.PatchRel32(smartExpired, x.Position);
            x.PatchRel32(smartDifferent, x.Position);
        }
    }
}
