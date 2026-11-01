using PX86;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;
using L = global::PX86.MicroLowerAsm.OpIndexes;

namespace PX86.PS2Emulator.VU.VU0
{
    public static unsafe partial class VU0_JITx86
    {
        // A lower NOP decodes to a negative index, exactly as the interpreter sees it.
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

        // Ops whose source operand comes out of a VF register. Their pair snapshots
        // that register before the upper half runs, so a lower op that reads what the
        // upper half is writing this cycle still sees the value from the cycle before.
        private static bool LowerReadsFsSource(int op) => op is
            L.ASM_LOWER_DIV or L.ASM_LOWER_RSQRT or
            L.ASM_LOWER_MOVE or L.ASM_LOWER_MR32 or L.ASM_LOWER_MTIR or
            L.ASM_LOWER_RINIT or L.ASM_LOWER_RXOR or
            L.ASM_LOWER_SQ or L.ASM_LOWER_SQD or L.ASM_LOWER_SQI or
            (>= L.ASM_LOWER_EATAN and <= L.ASM_LOWER_ESUM);

        // DIV and RSQRT take a second, scalar operand out of FT; SQRT reads only FT.
        private static bool LowerReadsFt(int op) =>
            op is L.ASM_LOWER_DIV or L.ASM_LOWER_RSQRT or L.ASM_LOWER_SQRT;

        private static bool LowerReadsVf(in VU0.VU_ICacheEntry p, int register)
        {
            VU0.VU_ICacheEntry local = p;
            return VU0.LowerVectorRead0(p.LowerIndex, ref local) == register ||
                   VU0.LowerVectorRead1(p.LowerIndex, ref local) == register;
        }

        private static void LoadLowerFsVector(X64Emitter x, byte xmm, in VU0.VU_ICacheEntry p, bool snapshotFs)
        {
            if (snapshotFs) x.MovdquLoad(xmm, X64Reg.RSP, Reg.ScratchVf);
            else x.MovdquLoad(xmm, Reg.Vu, Vu.VF + p.L_FS * 16);
        }

        private static void LoadLowerFsScalar(X64Emitter x, X64Reg target, in VU0.VU_ICacheEntry p, bool snapshotFs)
        {
            if (snapshotFs) x.Mov32(target, X64Reg.RSP, Reg.ScratchVf + p.L_FSF * 4);
            else x.Mov32(target, Reg.Vu, Vu.VF + p.L_FS * 16 + p.L_FSF * 4);
        }

        private static void LoadLowerFsScalarXmm(X64Emitter x, byte xmm, in VU0.VU_ICacheEntry p, bool snapshotFs)
        {
            if (snapshotFs) x.MovdXmmFromMem32(xmm, X64Reg.RSP, Reg.ScratchVf + p.L_FSF * 4);
            else x.MovdXmmFromMem32(xmm, Reg.Vu, Vu.VF + p.L_FS * 16 + p.L_FSF * 4);
        }

        private static void LoadLowerFtScalarXmm(X64Emitter x, byte xmm, in VU0.VU_ICacheEntry p, bool snapshotFt)
        {
            if (snapshotFt) x.MovdXmmFromMem32(xmm, X64Reg.RSP, Reg.ScratchFt);
            else x.MovdXmmFromMem32(xmm, Reg.Vu, Vu.VF + p.L_FT * 16 + p.L_FTF * 4);
        }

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
                    return true;

                case L.ASM_LOWER_XGKICK:
                    // VU0 has no PATH1/GIF transfer path, so hardware treats XGKICK as
                    // a no-op -- the same as the interpreter's LOWER_XGKICK.
                    return true;

                case L.ASM_LOWER_XTOP: case L.ASM_LOWER_XITOP:
                    if (p.L_IT == 0) return true;
                    x.Movzx32FromMem16(RAX, Reg.Vu,
                        p.LowerIndex == L.ASM_LOWER_XTOP ? Vu.TOP : Vu.ITOP);
                    x.MovMem16FromReg16(Reg.Vu, Vu.VI + p.L_IT * 2, RAX);
                    return true;

                default:
                    if (!SupportsLower(p.LowerIndex))
                        return false;
                    EmitBranch(x, in p, index);
                    return true;
            }
        }

        // ------------------------------------------------------------------
        //  FDIV (Q pipeline)
        // ------------------------------------------------------------------
        private static void EmitQ(X64Emitter x, in VU0.VU_ICacheEntry p, bool snapshotFs, bool snapshotFt)
        {
            bool sqrt = p.LowerIndex == L.ASM_LOWER_SQRT;
            bool rsqrt = p.LowerIndex == L.ASM_LOWER_RSQRT;

            LoadLowerFsScalarXmm(x, 0, in p, snapshotFs);
            LoadLowerFtScalarXmm(x, 1, in p, snapshotFt);
            ClampVector(x, 0);
            ClampVector(x, 1);

            x.Mov32(R8, Reg.Vu, Vu.STATUS);
            x.And32Imm(R8, ~0x30);
            x.MovdReg32FromXmm(RDX, 1);

            Span<int> done = stackalloc int[2];
            int doneCount = 0;
            if (!sqrt)
            {
                // A zero divisor produces the largest representable value with the
                // sign of the quotient, and raises the divide-by-zero or invalid flag.
                x.MovdReg32FromXmm(RCX, 0);
                x.MovReg32Reg32(R9, RCX);
                x.Xor32RegReg(R9, RDX);
                x.And32Imm(R9, unchecked((int)0x80000000));
                x.Test32Imm(RDX, 0x7FFFFFFF);
                int nonzero = x.JnzRel32Placeholder();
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

            if (sqrt) x.MovdquReg(0, 1); else x.Divss(0, 1);
            ClampVector(x, 0);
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
                uint[] coefficients =
                {
                    0xBE2AAAA4, // -0.166666567325592
                    0x3C088873, //  0.008333025500178
                    0xB9500D01, // -0.000198074136279
                    0x3638EF1D, //  0.000002601886990
                };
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
                uint[] coefficients =
                {
                    0x3D000cf5, // 0.031257584691048
                    0x3B29C0F0, // 0.002591371303424
                    0x392FC900, // 0.000171562001924
                    0x36B67A00, // 0.000005430199963
                    0x353961AC, // 0.000000690600018
                };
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
            uint[] coefficients =
            {
                0x3E4C40A6, 0xBE0E6C63, 0x3DC577DF, 0xBEAAA61C,
                0xBD6501C4, 0x3CB31652, 0xBB84D7E7,
            };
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

        // ------------------------------------------------------------------
        //  Memory
        // ------------------------------------------------------------------
        private static void EmitMemory(X64Emitter x, in VU0.VU_ICacheEntry p, bool suppressVector, bool snapshotFs)
        {
            int op = p.LowerIndex;
            bool vectorStore = op is L.ASM_LOWER_SQ or L.ASM_LOWER_SQD or L.ASM_LOWER_SQI;
            bool pre = op is L.ASM_LOWER_LQD or L.ASM_LOWER_SQD;
            bool post = op is L.ASM_LOWER_LQI or L.ASM_LOWER_SQI;
            bool store = vectorStore || op is L.ASM_LOWER_ISW or L.ASM_LOWER_ISWR;
            int addressReg = vectorStore ? p.L_IT : p.L_IS;

            if ((pre || post) && addressReg != 0) EmitBackupVI(x, addressReg);
            ReadVI(x, R8, addressReg);
            if (pre && addressReg != 0)
            {
                x.Add32Imm(R8, -1);
                x.MovMem16FromReg16(Reg.Vu, Vu.VI + addressReg * 2, R8);
            }
            if (post && addressReg != 0)
            {
                x.MovReg32Reg32(RAX, R8);
                x.Add32Imm(RAX, 1);
                x.MovMem16FromReg16(Reg.Vu, Vu.VI + addressReg * 2, RAX);
            }
            if (op is L.ASM_LOWER_LQ or L.ASM_LOWER_SQ or L.ASM_LOWER_ILW or L.ASM_LOWER_ISW)
                x.Add32Imm(R8, p.L_IMM11);

            x.And32Imm(R8, 0x7FF);
            x.MovReg32Reg32(R9, R8);
            x.Test32Imm(R9, 0x400);
            int toWindow = x.JnzRel32Placeholder();

            x.And32Imm(R8, 0xFF);
            x.Shl32Imm(R8, 4);
            x.Add64RegReg(R8, Reg.Data);
            int plainToBody = x.JmpRel32Placeholder();

            x.PatchRel32(toWindow, x.Position);
            x.MovReg32Reg32(R8, R9);
            x.And32Imm(R8, 0x3F);
            x.Cmp32Imm(R8, 0x20);
            int toHighWindow = x.JgeRel32Placeholder();
            x.Shl32Imm(R8, 4);
            x.MovReg64Imm64(RAX, (long)PX86.PS2Emulator.VU.VU1.VU1.NativeRegistersAddress);
            x.Add64RegReg(R8, RAX);
            int windowToBody = x.JmpRel32Placeholder();

            // ---- VU1's VI window and the control range above it ------------------
            // n = wq - 0x20; VU1's VI file starts at byte 512 of its register block
            // and each entry is a halfword, so the address is a plain 16-bit access
            // and no variable shift is needed.
            x.PatchRel32(toHighWindow, x.Position);
            int highDone;
            if (store)
            {
                // Only lane x reaches a VI, and qword 0x420 (VU1's VI0) is not
                // writable, matching the interpreter.
                if ((p.L_DEST & 0x8) == 0)
                {
                    highDone = x.JmpRel32Placeholder();
                }
                else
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
                    highDone = x.JmpRel32Placeholder();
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

                if (op is L.ASM_LOWER_ILW or L.ASM_LOWER_ILWR)
                {
                    if (p.L_IT != 0 && p.L_DEST != 0)
                        x.MovMem16FromReg16(Reg.Vu, Vu.VI + p.L_IT * 2, RCX);
                }
                else if (!suppressVector && p.L_FT != 0 && p.L_DEST != 0)
                {
                    // x takes the halfword, the other lanes read as zero.
                    x.MovdXmmFromReg32(0, RCX);
                    StoreVector(x, p.L_FT, p.L_DEST);
                }
                highDone = x.JmpRel32Placeholder();
            }

            // ---- VU0 RAM and VU1's VF window share this body ---------------------
            x.PatchRel32(plainToBody, x.Position);
            x.PatchRel32(windowToBody, x.Position);

            if (op is L.ASM_LOWER_ILW or L.ASM_LOWER_ILWR)
            {
                if (p.L_IT != 0 && p.L_DEST != 0)
                {
                    int lane = (p.L_DEST & 1) != 0 ? 3 : (p.L_DEST & 2) != 0 ? 2 : (p.L_DEST & 4) != 0 ? 1 : 0;
                    x.Mov32(RAX, R8, lane * 4);
                    x.MovMem16FromReg16(Reg.Vu, Vu.VI + p.L_IT * 2, RAX);
                }
            }
            else if (op is L.ASM_LOWER_ISW or L.ASM_LOWER_ISWR)
            {
                ReadVI(x, RAX, p.L_IT);
                x.And32Imm(RAX, 0xFFFF);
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

            x.PatchRel32(highDone, x.Position);
        }

        // ------------------------------------------------------------------
        //  R register (23-bit LFSR)
        // ------------------------------------------------------------------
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
        private static void EmitFlagInstruction(X64Emitter x, in VU0.VU_ICacheEntry p)
        {
            int op = p.LowerIndex;

            if (op == L.ASM_LOWER_FCSET)
            {
                x.MovReg32Imm32(R8, p.L_IMM24);
                PublishClip(x);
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
        }

        // Picks the newest flag-pipe entry that has actually reached its ready cycle,
        // falling back to the last committed value when all four are still in flight.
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
        private static void ReadVI(X64Emitter x, X64Reg dst, int reg)
        {
            if (reg == 0) x.Xor32RegReg(dst, dst);
            else x.Movsx32FromMem16(dst, Reg.Vu, Vu.VI + reg * 2);
        }

        // An integer result is not visible to a branch for two cycles; the branch
        // reads this backup instead of the register it just wrote.
        private static void EmitBackupVI(X64Emitter x, int reg)
        {
            x.CmpMem32Imm8(Reg.State, St.VIBackupCycles, 0);
            int expired = x.JleRel32Placeholder();
            x.Mov32(RAX, Reg.State, St.VIRegNumber);
            x.Cmp32Imm(RAX, reg);
            int same = x.JzRel32Placeholder();
            x.PatchRel32(expired, x.Position);
            ReadVI(x, RAX, reg);
            x.MovMem32(Reg.State, St.VIOldValue, RAX);
            x.MovMem32Imm32(Reg.State, St.VIRegNumber, reg);
            x.PatchRel32(same, x.Position);
            x.MovMem32Imm32(Reg.State, St.VIBackupCycles, 2);
        }

        private static void EmitInteger(X64Emitter x, in VU0.VU_ICacheEntry p)
        {
            bool immediate = p.LowerIndex is L.ASM_LOWER_IADDI or L.ASM_LOWER_IADDIU or L.ASM_LOWER_ISUBIU;
            int target = immediate ? p.L_IT : p.L_ID;
            if (target == 0) return;

            EmitBackupVI(x, target);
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
        }

        // ------------------------------------------------------------------
        //  Branches
        // ------------------------------------------------------------------
        private static void ReadBranchVI(X64Emitter x, X64Reg dst, int reg)
        {
            ReadVI(x, dst, reg);
            if (reg == 0) return;
            x.CmpMem32Imm8(Reg.State, St.VIBackupCycles, 0);
            int expired = x.JleRel32Placeholder();
            x.Mov32(RDX, Reg.State, St.VIRegNumber);
            x.Cmp32Imm(RDX, reg);
            int different = x.JnzRel32Placeholder();
            x.Mov32(dst, Reg.State, St.VIOldValue);
            x.PatchRel32(expired, x.Position);
            x.PatchRel32(different, x.Position);
        }

        private static void EmitBranch(X64Emitter x, in VU0.VU_ICacheEntry p, int index)
        {
            int skip = -1;
            switch (p.LowerIndex)
            {
                case L.ASM_LOWER_IBEQ: case L.ASM_LOWER_IBNE:
                    ReadBranchVI(x, RAX, p.L_IS);
                    ReadBranchVI(x, RCX, p.L_IT);
                    x.Cmp32RegReg(RAX, RCX);
                    skip = p.LowerIndex == L.ASM_LOWER_IBEQ
                        ? x.JnzRel32Placeholder()
                        : x.JzRel32Placeholder();
                    break;

                case L.ASM_LOWER_IBGEZ: case L.ASM_LOWER_IBGTZ:
                case L.ASM_LOWER_IBLEZ: case L.ASM_LOWER_IBLTZ:
                    ReadBranchVI(x, RAX, p.L_IS);
                    x.Cmp32Imm(RAX, 0);
                    skip = p.LowerIndex switch
                    {
                        L.ASM_LOWER_IBGEZ => x.JlRel32Placeholder(),
                        L.ASM_LOWER_IBGTZ => x.JleRel32Placeholder(),
                        L.ASM_LOWER_IBLEZ => x.JgRel32Placeholder(),
                        _ => x.JgeRel32Placeholder(),
                    };
                    break;
            }

            if (p.LowerIndex is L.ASM_LOWER_JR or L.ASM_LOWER_JALR)
            {
                ReadVI(x, R8, p.L_IS);
                x.Shl32Imm(R8, 3);
                x.And32Imm(R8, 0x0FFF);
            }
            else
            {
                x.MovReg32Imm32(R8, ((index + 1 + p.L_IMM11) << 3) & 0x0FFF);
            }

            if ((p.LowerIndex is L.ASM_LOWER_BAL or L.ASM_LOWER_JALR) && p.L_IT != 0)
            {
                // The link register holds the pair after the delay pair -- which, when
                // this branch sits in another branch's delay slot, is that branch's own
                // target rather than the next address in memory.
                x.MovReg32Imm32(RAX, index + 2);
                x.CmpMem32Imm8(X64Reg.RSP, Reg.ScratchBranch, 0);
                int normalLink = x.JzRel32Placeholder();
                x.Mov32(RAX, X64Reg.RSP, Reg.ScratchTarget);
                x.Add32Imm(RAX, 8);
                x.Shr32Imm(RAX, 3);
                x.PatchRel32(normalLink, x.Position);
                x.MovMem16FromReg16(Reg.Vu, Vu.VI + p.L_IT * 2, RAX);
            }

            // A branch that issues inside another branch's delay pair does not take
            // effect next pair -- the one already in flight does. It is parked until
            // that one has been applied.
            x.CmpMem32Imm8(X64Reg.RSP, Reg.ScratchBranch, 0);
            int notInDelaySlot = x.JzRel32Placeholder();
            x.MovMem32(Reg.State, St.DelayBranchTarget, R8);
            x.MovMem32Imm32(Reg.State, St.DelayBranchPending, 1);
            int issued = x.JmpRel32Placeholder();
            x.PatchRel32(notInDelaySlot, x.Position);
            x.MovMem32(Reg.State, St.BranchTarget, R8);
            x.MovMem32Imm32(Reg.State, St.BranchPending, 1);
            x.PatchRel32(issued, x.Position);
            if (skip >= 0) x.PatchRel32(skip, x.Position);
        }
    }
}
