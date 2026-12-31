using PX86;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;
using L = global::PX86.MicroLowerAsm.OpIndexes;

namespace PX86.PS2Emulator.VU.VU1
{
    public static unsafe partial class VU1_JITx86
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
        private static int LowerTarget(in VU1.VU_ICacheEntry p)
        {
            VU1.VU_ICacheEntry local = p;
            return VU1.LowerVectorWrite(p.LowerIndex, ref local);
        }

        private static bool LowerHasNonVectorSideEffect(int op) => VU1.LowerHasNonVectorSideEffect(op);
        private static bool LowerWritesClip(int op) => VU1.LowerWritesClip(op);
        private static bool LowerReadsClip(int op) => VU1.LowerReadsClip(op);
        private static bool LowerWritesQ(int op) => VU1.LowerWritesQ(op);
        private static bool LowerWritesP(int op) => VU1.LowerWritesP(op);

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

        private static bool LowerReadsVf(in VU1.VU_ICacheEntry p, int register)
        {
            VU1.VU_ICacheEntry local = p;
            return VU1.LowerVectorRead0(p.LowerIndex, ref local) == register ||
                   VU1.LowerVectorRead1(p.LowerIndex, ref local) == register;
        }

        private static void LoadLowerFsVector(X64Emitter x, byte xmm, in VU1.VU_ICacheEntry p, bool snapshotFs)
        {
            if (snapshotFs) x.MovdquLoad(xmm, X64Reg.RSP, Reg.ScratchVf);
            else LoadVf(x, xmm, p.L_FS);
        }

        private static void LoadLowerFsScalar(X64Emitter x, X64Reg target, in VU1.VU_ICacheEntry p, bool snapshotFs)
        {
            if (snapshotFs) x.Mov32(target, X64Reg.RSP, Reg.ScratchVf + p.L_FSF * 4);
            else if (_smartEmit && _smartVfCache[p.L_FS] >= 0) x.Pextrd(target, (byte)_smartVfCache[p.L_FS], (byte)p.L_FSF);
            else x.Mov32(target, VfBase(p.L_FS), VfDisp(p.L_FS) + p.L_FSF * 4);
        }

        private static void LoadLowerFsScalarXmm(X64Emitter x, byte xmm, in VU1.VU_ICacheEntry p, bool snapshotFs)
        {
            if (snapshotFs) x.MovdXmmFromMem32(xmm, X64Reg.RSP, Reg.ScratchVf + p.L_FSF * 4);
            else if (_smartEmit && _smartVfCache[p.L_FS] >= 0) x.Insertps(xmm, (byte)_smartVfCache[p.L_FS], (byte)((p.L_FSF << 6) | 0x0E));
            else x.MovdXmmFromMem32(xmm, VfBase(p.L_FS), VfDisp(p.L_FS) + p.L_FSF * 4);
        }

        private static void LoadLowerFtScalarXmm(X64Emitter x, byte xmm, in VU1.VU_ICacheEntry p, bool snapshotFt)
        {
            if (snapshotFt) x.MovdXmmFromMem32(xmm, X64Reg.RSP, Reg.ScratchFt);
            else if (_smartEmit && _smartVfCache[p.L_FT] >= 0) x.Insertps(xmm, (byte)_smartVfCache[p.L_FT], (byte)((p.L_FTF << 6) | 0x0E));
            else x.MovdXmmFromMem32(xmm, VfBase(p.L_FT), VfDisp(p.L_FT) + p.L_FTF * 4);
        }

        private static bool EmitLower(X64Emitter x, in VU1.VU_ICacheEntry p, int index,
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
                    if (_smartPDue)
                    {
                        LoadBroadcast(x, 0, Reg.Vu, Vu.P);
                        StoreVector(x, p.L_FT, p.L_DEST);
                        return true;
                    }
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
                    WriteVI(x, p.L_IT, RAX);
                    return true;

                case L.ASM_LOWER_XGKICK:
                    // The instruction itself is just the request: take the live VI as a
                    // quadword address and record it. Handing the packet to the GIF is
                    // the one part that belongs outside the VU core, so the pair retires
                    // normally and its tail leaves the chain for that.
                    ReadVI(x, RAX, p.L_IS);
                    x.And32Imm(RAX, 0x3FF);
                    x.MovMem32(Reg.State, St.XgkickRequestAddress, RAX);
                    x.MovMem32Imm32(Reg.State, St.XgkickRequestPending, 1);
                    // A new transfer: its extent is walked afresh.
                    x.MovMem32Imm32(Reg.State, St.XgkickExtentLen, -1);
                    return true;

                case L.ASM_LOWER_XTOP: case L.ASM_LOWER_XITOP:
                    if (p.L_IT == 0) return true;
                    x.Movzx32FromMem16(RAX, Reg.Vu,
                        p.LowerIndex == L.ASM_LOWER_XTOP ? Vu.TOP : Vu.ITOP);
                    WriteVI(x, p.L_IT, RAX);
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
        private static bool LowerOperandInRange(in VU1.VU_ICacheEntry p, int reg, bool snapshot)
        {
            if (!_smartEmit || ((_smartClampedVf >> reg) & 1) == 0)
                return false;
            return snapshot || reg == 0 || UpperTarget(in p) != reg;
        }

        private static void EmitQ(X64Emitter x, in VU1.VU_ICacheEntry p, bool snapshotFs, bool snapshotFt)
        {
            bool sqrt = p.LowerIndex == L.ASM_LOWER_SQRT;
            bool rsqrt = p.LowerIndex == L.ASM_LOWER_RSQRT;

            LoadLowerFsScalarXmm(x, 0, in p, snapshotFs);
            LoadLowerFtScalarXmm(x, 1, in p, snapshotFt);
            // An operand smartVU knows is in range at this pair needs no clamp: the
            // pre-pair value is what is read (a snapshot, or a register the upper half
            // leaves alone).
            if (!LowerOperandInRange(in p, p.L_FS, snapshotFs)) ClampVector(x, 0);
            if (!LowerOperandInRange(in p, p.L_FT, snapshotFt)) ClampVector(x, 1);

            x.Mov32(R8, Reg.Vu, Vu.STATUS);
            x.And32Imm(R8, ~0x30);
            x.MovdReg32FromXmm(RDX, 1);

            List<int> done = new List<int>(2);
            int zeroDivisor = -1;
            if (!sqrt)
            {
                // A zero divisor produces the largest representable value with the
                // sign of the quotient, and raises the divide-by-zero or invalid flag.
                // The quotient's sign is only needed on this cold zero-divisor path.
                x.Test32Imm(RDX, 0x7FFFFFFF);
                if (_smartV2Emit)
                    zeroDivisor = x.JzRel32Placeholder();   // out of line, below
                else
                {
                    int nonzero = x.JnzRel32Placeholder();
                    ZeroDivisor();
                    x.PatchRel32(nonzero, x.Position);
                }
            }
            void ZeroDivisor()
            {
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
                done.Add(x.JmpRel32Placeholder());
                x.PatchRel32(numeratorNonzero, x.Position);
                x.Or32Imm(R8, 0x820);
                x.Or32Imm(R9, 0x7F7FFFFF);
                x.MovdXmmFromReg32(0, R9);
                done.Add(x.JmpRel32Placeholder());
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

            // In range by construction (MXCSR 0xFFC0, see EmitArithmetic): a finite
            // quotient or root of in-range operands, with zero divisors handled above.
            if (sqrt) x.MovdquReg(0, 1); else x.Divss(0, 1);
            int divided = x.Position;
            if (zeroDivisor >= 0)
                x.AddColdPath(zeroDivisor, _ =>
                {
                    ZeroDivisor();
                    for (int i = 0; i < done.Count; i++) x.PatchRel32(done[i], divided);
                });
            else
                for (int i = 0; i < done.Count; i++) x.PatchRel32(done[i], x.Position);

            // The result lands in Q only when the pipeline drains, so it is parked
            // here and published by the cycle routine.
            x.MovdStore(Reg.State, St.PendingQ, 0);
            x.MovMem32(Reg.State, St.PendingQStatus, R8);
            x.MovMem32Imm32(Reg.State, St.PendingQValid, 1);
            x.MovMem32Imm32(Reg.State, St.QBusy, rsqrt ? 13 : 7);
        }

        // ------------------------------------------------------------------
        //  EFU (P pipeline)
        // ------------------------------------------------------------------
        private static void EmitP(X64Emitter x, in VU1.VU_ICacheEntry p, bool snapshotFs)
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
                    negative = x.JccRel8Placeholder(0x82);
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
                if (negative >= 0) x.PatchRel8(negative, x.Position);

                latency = ShortEfuLatency(op);
            }

            x.MovdStore(Reg.Vu, Vu.P, 0);
            x.MovMem32Imm32(Reg.State, St.PBusy, latency);
        }

        private static int ShortEfuLatency(int op) => op switch
        {
            L.ASM_LOWER_ESADD => 11,
            L.ASM_LOWER_ERLENG => 24,
            L.ASM_LOWER_ELENG or L.ASM_LOWER_ERSADD or L.ASM_LOWER_ERSQRT => 18,
            _ => 12,
        };

        // atan(x) around pi/4, in the coefficient order microVU applies.
        private static void EmitAtan(X64Emitter x, in VU1.VU_ICacheEntry p)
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
        private static void EmitMemory(X64Emitter x, in VU1.VU_ICacheEntry p, bool suppressVector, bool snapshotFs)
        {
            int op = p.LowerIndex;
            bool vectorStore = op is L.ASM_LOWER_SQ or L.ASM_LOWER_SQD or L.ASM_LOWER_SQI;
            bool pre = op is L.ASM_LOWER_LQD or L.ASM_LOWER_SQD;
            bool post = op is L.ASM_LOWER_LQI or L.ASM_LOWER_SQI;
            int addressReg = vectorStore ? p.L_IT : p.L_IS;

            // smartV2: VI00 is always zero, so an access through it has a compile-time
            // address -- [data + constant], no address arithmetic at all. (VI00 is never
            // written back, and --VI00 still forms 0xFFFF, which wraps to qword 0x3FF.)
            if (_smartV2Emit && addressReg == 0)
            {
                int qword = (pre ? -1 : 0) +
                    (op is L.ASM_LOWER_LQ or L.ASM_LOWER_SQ or L.ASM_LOWER_ILW or L.ASM_LOWER_ISW ? p.L_IMM11 : 0);
                int at = (qword & 0x3FF) << 4;
                if (op is L.ASM_LOWER_ILW or L.ASM_LOWER_ILWR)
                {
                    if (p.L_IT == 0) return;
                    int lane = ((p.L_DEST & 0xE) == 0)
                        ? 3
                        : ((p.L_DEST & 0x4) != 0 ? 1 : 0) | ((p.L_DEST & 0x2) != 0 ? 2 : 0);
                    // A VI in a register is the sign-extended low half.
                    if (ViHost(p.L_IT, out X64Reg loaded))
                    {
                        x.Movsx32FromMem16(loaded, Reg.Data, at + lane * 4);
                        if (!_smartV2Emit)
                            x.MovMem16FromReg16(Reg.Vu, Vu.VI + p.L_IT * 2, loaded);
                    }
                    else
                    {
                        x.Mov32(RAX, Reg.Data, at + lane * 4);
                        x.MovMem16FromReg16(Reg.Vu, Vu.VI + p.L_IT * 2, RAX);
                    }
                    return;
                }
                if (op is L.ASM_LOWER_ISW or L.ASM_LOWER_ISWR)
                {
                    if (p.L_IT == 0) x.Xor32RegReg(RAX, RAX);
                    else if (ViHost(p.L_IT, out X64Reg stored)) x.Movzx32FromReg16(RAX, stored);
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
                            x.StoreLanesBaseIndex(Reg.Data, X64Reg.RSP, at, cachedFs, BlendMask(p.L_DEST));
                        return;
                    }
                    LoadLowerFsVector(x, 0, in p, snapshotFs);
                    if (p.L_DEST == 15) x.MovdquStore(Reg.Data, at, 0);
                    else x.StoreLanesBaseIndex(Reg.Data, X64Reg.RSP, at, 0, BlendMask(p.L_DEST));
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

            // smartV2 forms the address in a register that needs no REX prefix.
            X64Reg addr = !_smartV2Emit ? R8
                : vectorStore || op is L.ASM_LOWER_LQ or L.ASM_LOWER_LQD or L.ASM_LOWER_LQI ? RAX : RCX;
            // Whole qwords at VI + offset: the add and half the shift in one LEA, the rest in the
            // access's scale. The mask keeps the ten bits the address wraps in, one up.
            if (_smartV2Emit && p.L_DEST == 15 && p.L_IMM11 != 0 &&
                (op == L.ASM_LOWER_LQ || op == L.ASM_LOWER_SQ && !snapshotFs))
            {
                if (!vectorStore && (suppressVector || p.L_FT == 0))
                    return;
                X64Reg index = RAX;
                if (ViHost(addressReg, out X64Reg based)) index = based;
                else ReadVI(x, RAX, addressReg);
                x.Lea32Index2(RAX, index, p.L_IMM11 * 2);
                x.And32Imm(RAX, 0x7FE);
                byte value = 0;
                int cached = _smartVfCache[vectorStore ? p.L_FS : p.L_FT];
                if (cached >= 0) value = (byte)cached;
                if (vectorStore)
                {
                    if (cached < 0) LoadLowerFsVector(x, 0, in p, snapshotFs);
                    x.MovdquStoreBaseIndex(Reg.Data, RAX, value, 3);
                }
                else
                {
                    x.MovdquLoadBaseIndex(value, Reg.Data, RAX, 3);
                    if (cached < 0) x.MovdquStore(VfBase(p.L_FT), VfDisp(p.L_FT), 0);
                }
                return;
            }
            X64Reg step = addr == RAX ? R8 : RAX;
            if ((pre || post) && addressReg != 0) EmitBackupVI(x, addressReg);
            bool offsetFolded = false;
            if (_smartV2Emit && (pre || post) && ViHost(addressReg, out X64Reg stepped))
            {
                if (post)
                    x.MovReg32Reg32(addr, stepped);
                x.Add32Imm(stepped, pre ? -1 : 1);
                x.Movsx32FromReg16(stepped, stepped);
                if (pre)
                    x.MovReg32Reg32(addr, stepped);
                pre = false;
                post = false;
            }
            else if (_smartV2Emit && (pre || post) && addressReg != 0)
            {
                // smartV2: the step is one 16-bit add on the register file and the address
                // a zero-extending load (only its low ten bits are used): --VI loads after
                // the add, VI++ before it.
                if (pre)
                {
                    x.Add16MemImm(Reg.Vu, Vu.VI + addressReg * 2, -1);
                    x.Movzx32FromMem16(addr, Reg.Vu, Vu.VI + addressReg * 2);
                }
                else
                {
                    x.Movzx32FromMem16(addr, Reg.Vu, Vu.VI + addressReg * 2);
                    x.Add16MemImm(Reg.Vu, Vu.VI + addressReg * 2, 1);
                }
                pre = false;
                post = false;
            }
            else if (!pre && !post && ViHost(addressReg, out X64Reg offsetBase) &&
                op is L.ASM_LOWER_LQ or L.ASM_LOWER_SQ or L.ASM_LOWER_ILW or L.ASM_LOWER_ISW && p.L_IMM11 != 0)
            {
                // The cached VI plus the offset in one LEA: the ADD below is folded in.
                x.Lea32(addr, offsetBase, p.L_IMM11);
                offsetFolded = true;
            }
            else
                ReadVI(x, addr, addressReg);
            if (pre)
            {
                // The decrement is part of effective-address formation even for VI0.
                // VI0 only suppresses the architectural write-back.  Thus (--VI0)
                // becomes 0xFFFF and the later 10-bit VU1 qword mask selects 0x3FF.
                x.Add32Imm(addr, -1);
                if (addressReg != 0)
                {
                    x.MovMem16FromReg16(Reg.Vu, Vu.VI + addressReg * 2, addr);
                    if (ViHost(addressReg, out X64Reg down)) x.Movsx32FromReg16(down, addr);
                }
            }
            if (post && addressReg != 0)
            {
                x.MovReg32Reg32(step, addr);
                x.Add32Imm(step, 1);
                x.MovMem16FromReg16(Reg.Vu, Vu.VI + addressReg * 2, step);
                if (ViHost(addressReg, out X64Reg up)) x.Movsx32FromReg16(up, step);
            }
            if (op is L.ASM_LOWER_LQ or L.ASM_LOWER_SQ or L.ASM_LOWER_ILW or L.ASM_LOWER_ISW &&
                !(_smartV2Emit && p.L_IMM11 == 0) && !offsetFolded)
                x.Add32Imm(addr, p.L_IMM11);

            // VU1 data memory is 16 KB of quadwords and the address wraps inside it.
            x.And32Imm(addr, 0x3FF);
            x.Shl32Imm(addr, 4);

            // smartV2: a full-vector LQ/SQ addresses [data + offset] directly -- no ADD --
            // and an LQ into a VF the run keeps in a register loads straight into it.
            if (_smartV2Emit && p.L_DEST == 15 && op is L.ASM_LOWER_LQ or L.ASM_LOWER_LQD or L.ASM_LOWER_LQI)
            {
                if (suppressVector || p.L_FT == 0)
                    return;
                if (_smartVfCache[p.L_FT] >= 0)
                    x.MovdquLoadBaseIndex((byte)_smartVfCache[p.L_FT], Reg.Data, addr);
                else
                {
                    x.MovdquLoadBaseIndex(0, Reg.Data, addr);
                    x.MovdquStore(VfBase(p.L_FT), VfDisp(p.L_FT), 0);
                }
                return;
            }
            if (_smartV2Emit && p.L_DEST == 15 && vectorStore && !snapshotFs)
            {
                if (_smartVfCache[p.L_FS] >= 0)
                    x.MovdquStoreBaseIndex(Reg.Data, addr, (byte)_smartVfCache[p.L_FS]);
                else
                {
                    LoadLowerFsVector(x, 0, in p, snapshotFs);
                    x.MovdquStoreBaseIndex(Reg.Data, addr, 0);
                }
                return;
            }
            // smartV2: every other access addresses [data + offset + lane] directly too.
            if (_smartV2Emit)
            {
                if (op is L.ASM_LOWER_ILW or L.ASM_LOWER_ILWR)
                {
                    if (p.L_IT == 0) return;
                    int lane = ((p.L_DEST & 0xE) == 0)
                        ? 3
                        : ((p.L_DEST & 0x4) != 0 ? 1 : 0) | ((p.L_DEST & 0x2) != 0 ? 2 : 0);
                    if (ViHost(p.L_IT, out X64Reg loaded))
                    {
                        x.Movsx32FromMem16BaseIndexDisp(loaded, Reg.Data, addr, lane * 4);
                        if (!_smartV2Emit)
                            x.MovMem16FromReg16(Reg.Vu, Vu.VI + p.L_IT * 2, loaded);
                    }
                    else
                    {
                        x.Mov32BaseIndexDisp(RAX, Reg.Data, addr, lane * 4);
                        x.MovMem16FromReg16(Reg.Vu, Vu.VI + p.L_IT * 2, RAX);
                    }
                    return;
                }
                if (op is L.ASM_LOWER_ISW or L.ASM_LOWER_ISWR)
                {
                    if (p.L_IT == 0) x.Xor32RegReg(RAX, RAX);
                    else if (ViHost(p.L_IT, out X64Reg stored)) x.Movzx32FromReg16(RAX, stored);
                    else x.Movzx32FromMem16(RAX, Reg.Vu, Vu.VI + p.L_IT * 2);
                    for (int lane = 0; lane < 4; lane++)
                        if ((p.L_DEST & (8 >> lane)) != 0)
                            x.MovMem32BaseIndexDisp(Reg.Data, addr, lane * 4, RAX);
                    return;
                }
                if (vectorStore)
                {
                    // A partial store (a full one returned above).
                    if (p.L_DEST == 0)
                        return;
                    byte value = 0;
                    if (!snapshotFs && _smartVfCache[p.L_FS] >= 0)
                        value = (byte)_smartVfCache[p.L_FS];
                    else
                        LoadLowerFsVector(x, 0, in p, snapshotFs);
                    x.StoreLanesBaseIndex(Reg.Data, addr, 0, value, BlendMask(p.L_DEST));
                    return;
                }
                if (suppressVector || p.L_FT == 0 || p.L_DEST == 0)
                    return;
                x.MovdquLoadBaseIndexDisp(0, Reg.Data, addr, 0);
                StoreVector(x, p.L_FT, p.L_DEST);
                return;
            }
            x.Add64RegReg(R8, Reg.Data);

            if (op is L.ASM_LOWER_ILW or L.ASM_LOWER_ILWR)
            {
                if (p.L_IT == 0) return;
                // ILW/ILWR dest is a scalar lane code, not a vector mask.  Hardware:
                // y -> code bit 0, z -> code bit 1; x contributes neither bit and w is
                // unwired.  A field containing only w -- or no dest bits at all -- reads w.
                int lane = ((p.L_DEST & 0xE) == 0)
                    ? 3
                    : ((p.L_DEST & 0x4) != 0 ? 1 : 0) | ((p.L_DEST & 0x2) != 0 ? 2 : 0);
                x.Mov32(RAX, R8, lane * 4);
                WriteVI(x, p.L_IT, RAX);
            }
            else if (op is L.ASM_LOWER_ISW or L.ASM_LOWER_ISWR)
            {
                // smartV2: one zero-extending load instead of sign-extend + mask.
                if (_smartV2Emit && p.L_IT != 0)
                {
                    if (ViHost(p.L_IT, out X64Reg stored)) x.Movzx32FromReg16(RAX, stored);
                    else x.Movzx32FromMem16(RAX, Reg.Vu, Vu.VI + p.L_IT * 2);
                }
                else
                {
                    ReadVI(x, RAX, p.L_IT);
                    x.And32Imm(RAX, 0xFFFF);
                }
                for (int lane = 0; lane < 4; lane++)
                    if ((p.L_DEST & (8 >> lane)) != 0)
                        x.MovMem32(R8, lane * 4, RAX);
            }
            else if (vectorStore)
            {
                if (_smartEmit && SmartPeepholeEnabled && !snapshotFs && _smartVfCache[p.L_FS] >= 0 && p.L_DEST != 0)
                {
                    // Straight from the register smartVU keeps the VF in.
                    byte cachedFs = (byte)_smartVfCache[p.L_FS];
                    if (p.L_DEST == 15)
                        x.MovdquStore(R8, 0, cachedFs);
                    else
                    {
                        x.MovdquLoad(5, R8, 0);
                        x.Blendps(5, cachedFs, BlendMask(p.L_DEST));
                        x.MovdquStore(R8, 0, 5);
                    }
                    return;
                }
                LoadLowerFsVector(x, 0, in p, snapshotFs);
                StoreVectorAt(x, R8, 0, p.L_DEST);
            }
            else if (!suppressVector && p.L_FT != 0 && p.L_DEST != 0)
            {
                x.MovdquLoad(0, R8, 0);
                StoreVector(x, p.L_FT, p.L_DEST);
            }
        }

        // ------------------------------------------------------------------
        //  R register (23-bit LFSR)
        // ------------------------------------------------------------------
        private static void EmitRandom(X64Emitter x, in VU1.VU_ICacheEntry p, bool suppressVector, bool snapshotFs)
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
        private static void EmitFlagInstruction(X64Emitter x, in VU1.VU_ICacheEntry p)
        {
            int op = p.LowerIndex;

            if (op == L.ASM_LOWER_FCSET)
            {
                x.MovReg32Imm32(R8, p.L_IMM24);
                if (_smartEmit && _smartSkipClipRing) x.MovMem32(Reg.Vu, Vu.CLIP, R8);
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
                if (_smartEmit && _smartFlagReadSlot >= 0)
                {
                    x.Mov32(RAX, Reg.State, St.FlagLatch + _smartFlagReadSlot * 4);
                }
                else
                    ReadVisibleFlag(x, Vu.ClipPipe, Vu.ClipReady, St.CommittedClip, St.CommittedClipReady);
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
                if (_smartEmit && _smartFlagReadSlot >= 0)
                {
                    x.Mov32(RAX, Reg.State, St.FlagLatch + _smartFlagReadSlot * 4);
                }
                else
                    ReadVisibleFlag(x, Vu.MacPipe, Vu.FlagReady, St.CommittedMac, St.CommittedFlagReady);
                if (_smartV2Emit && op != L.ASM_LOWER_FMEQ && ViHost(p.L_IS, out X64Reg mask))
                {
                    if (op == L.ASM_LOWER_FMAND) x.And32RegReg(RAX, mask);
                    else x.Or32RegReg(RAX, mask);
                    WriteVI(x, target, RAX);
                    return;
                }
                if (_smartV2Emit && op != L.ASM_LOWER_FMEQ && p.L_IS != 0)
                {
                    // smartV2: only the low 16 bits are stored, so a 16-bit AND/OR on the
                    // register file is the whole op -- in place when VIt is VIs.
                    byte form = op == L.ASM_LOWER_FMAND ? (byte)0x21 : (byte)0x09;
                    if (target == p.L_IS)
                    {
                        x.Alu16MemReg(form, Reg.Vu, Vu.VI + target * 2, RAX);
                        return;
                    }
                    x.Alu16RegMem((byte)(form + 2), RAX, Reg.Vu, Vu.VI + p.L_IS * 2);
                    WriteVI(x, target, RAX);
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
                ReadVisibleFlag(x, Vu.StatusPipe, Vu.FlagReady, St.CommittedStatus, St.CommittedFlagReady);
                x.And32Imm(RAX, 0xFFF);
                if (op == L.ASM_LOWER_FSAND) x.And32Imm(RAX, p.L_IMM12 & 0xFFF);
                else if (op == L.ASM_LOWER_FSOR) x.Or32Imm(RAX, p.L_IMM12 & 0xFFF);
                else { x.Cmp32Imm(RAX, p.L_IMM12 & 0xFFF); x.SetccReg8(0x94, RAX); x.Movzx32FromReg8(RAX, RAX); }
            }

            WriteVI(x, target, RAX);
        }

        // Picks the newest flag-pipe entry that has actually reached its ready cycle,
        // falling back to the last committed value when all four are still in flight.
        private static void ReadVisibleFlag(X64Emitter x, int values, int ready, int committed,
            int committedReady)
        {
            if (_smartV2Emit)
            {
                // Each write is ready later than the one before it, so the slots are in ready
                // order: walking back from the newest, the first ready one is the newest ready
                // one. Nearly always that is the newest itself.
                x.Mov32(RCX, Reg.Vu, ready == Vu.ClipReady ? Vu.NextClipWrite : Vu.NextFlagWrite);
                x.Add32Imm(RCX, 3);
                x.And32Imm(RCX, 3);
                x.Mov64BaseIndexScale8Disp32(RDX, Reg.Vu, RCX, ready);
                x.Cmp64(RDX, Reg.Vu, Vu.FlagCycle);
                int future0 = x.JgRel32Placeholder();
                int found = x.Position;
                x.Mov32BaseIndexScale4Disp32(RAX, Reg.Vu, RCX, values);
                int read = x.Position;
                x.AddColdPath(future0, c =>
                {
                    for (int back = 1; back < 4; back++)
                    {
                        c.Add32Imm(RCX, 3);
                        c.And32Imm(RCX, 3);
                        c.Mov64BaseIndexScale8Disp32(RDX, Reg.Vu, RCX, ready);
                        c.Cmp64(RDX, Reg.Vu, Vu.FlagCycle);
                        c.PatchRel32(c.JleRel32Placeholder(), found);
                    }
                    c.Mov32(RAX, Reg.State, committed);
                    c.PatchRel32(c.JmpRel32Placeholder(), read);
                });
                return;
            }
            x.Mov32(RAX, Reg.State, committed);
            x.Mov64(RCX, Reg.State, committedReady);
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
        // The register a program keeps a VI in, sign-extended, for its whole run.
        private static bool ViHost(int reg, out X64Reg host)
        {
            int kept = _smartEmit ? _smartViHost[reg] : -1;
            host = (X64Reg)Math.Max(kept, 0);
            return kept >= 0;
        }

        // VI = the low 16 bits of src. smartV2 leaves a kept VI's slot to the flush on the way out.
        private static void WriteVI(X64Emitter x, int reg, X64Reg src)
        {
            bool held = ViHost(reg, out X64Reg host);
            if (!held || !_smartV2Emit)
                x.MovMem16FromReg16(Reg.Vu, Vu.VI + reg * 2, src);
            if (held)
                x.Movsx32FromReg16(host, src);
        }

        private static void ReadVI(X64Emitter x, X64Reg dst, int reg)
        {
            if (reg == 0) x.Xor32RegReg(dst, dst);
            else if (ViHost(reg, out X64Reg host)) x.MovReg32Reg32(dst, host);
            else x.Movsx32FromMem16(dst, Reg.Vu, Vu.VI + reg * 2);
        }

        private static void ReadVIPlus(X64Emitter x, X64Reg dst, int reg, int add)
        {
            if (reg == 0) x.MovReg32Imm32(dst, add);
            else if (add != 0 && ViHost(reg, out X64Reg host)) x.Lea32(dst, host, add);
            else
            {
                ReadVI(x, dst, reg);
                if (add != 0) x.Add32Imm(dst, add);
            }
        }

        // An integer result is not visible to a branch for two cycles; the branch
        // reads this backup instead of the register it just wrote.
        private static void EmitBackupVI(X64Emitter x, int reg)
        {
            if (_smartEmit)
            {
                if (_smartSkipViBackup)
                    return;
                // RCX = now. Still live (now < expire) for this same register: keep the
                // value it already holds. Otherwise back up the current value. Either way
                // the window restarts: expire = now + 2.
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
                return;
            }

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

        private static void EmitInteger(X64Emitter x, in VU1.VU_ICacheEntry p)
        {
            bool immediate = p.LowerIndex is L.ASM_LOWER_IADDI or L.ASM_LOWER_IADDIU or L.ASM_LOWER_ISUBIU;
            int target = immediate ? p.L_IT : p.L_ID;
            if (target == 0) return;

            EmitBackupVI(x, target);
            if (!immediate && _smartEmit && SmartPeepholeEnabled && (p.L_IS == 0 || p.L_IT == 0))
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
                WriteVI(x, target, RAX);
                return;
            }
            bool targetHeld = ViHost(target, out X64Reg kept);
            if (immediate && _smartV2Emit && p.L_IS == target && targetHeld)
            {
                int add = p.LowerIndex == L.ASM_LOWER_IADDI ? p.L_IMM5 : p.L_IMM15;
                x.Add32Imm(kept, p.LowerIndex == L.ASM_LOWER_ISUBIU ? -add : add);
                x.Movsx32FromReg16(kept, kept);
                return;
            }
            if (immediate && _smartV2Emit && p.L_IS == target)
            {
                // VI += imm on itself: one 16-bit add in memory (wraps exactly as the
                // 16-bit store of the 32-bit sum did).
                int add = p.LowerIndex == L.ASM_LOWER_IADDI ? p.L_IMM5 : p.L_IMM15;
                x.Add16MemImm(Reg.Vu, Vu.VI + target * 2, p.LowerIndex == L.ASM_LOWER_ISUBIU ? -add : add);
                return;
            }
            if (immediate && _smartV2Emit && p.L_IS == 0)
            {
                // VI00 + imm: a constant.
                int imm = p.LowerIndex == L.ASM_LOWER_IADDI ? p.L_IMM5 : p.L_IMM15;
                int value = p.LowerIndex == L.ASM_LOWER_ISUBIU ? -imm : imm;
                if (targetHeld)
                    x.MovReg32Imm32(kept, (short)value);
                else
                    x.MovMem16Imm16(Reg.Vu, Vu.VI + target * 2, value);
                return;
            }
            if (!immediate && _smartV2Emit)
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
                if (targetHeld && target == p.L_IS && ViHost(p.L_IT, out X64Reg other))
                {
                    // Both in registers; AND and OR of two sign-extended values are sign-extended.
                    switch (p.LowerIndex)
                    {
                        case L.ASM_LOWER_IADD: x.Add32RegReg(kept, other); break;
                        case L.ASM_LOWER_ISUB: x.Sub32RegReg(kept, other); break;
                        case L.ASM_LOWER_IAND: x.And32RegReg(kept, other); break;
                        case L.ASM_LOWER_IOR: x.Or32RegReg(kept, other); break;
                    }
                    if (p.LowerIndex is L.ASM_LOWER_IADD or L.ASM_LOWER_ISUB)
                        x.Movsx32FromReg16(kept, kept);
                    return;
                }
                if (!targetHeld &&
                    (target == p.L_IS || (target == p.L_IT && p.LowerIndex != L.ASM_LOWER_ISUB)))
                {
                    // VI op= other: one read, one read-modify-write.
                    ReadVI(x, RAX, target == p.L_IS ? p.L_IT : p.L_IS);
                    x.Alu16MemReg(memForm, Reg.Vu, Vu.VI + target * 2, RAX);
                    return;
                }
                if (p.L_IT != 0 && !ViHost(p.L_IT, out _))
                {
                    ReadVI(x, RAX, p.L_IS);
                    x.Alu16RegMem((byte)(memForm + 2), RAX, Reg.Vu, Vu.VI + p.L_IT * 2);
                    WriteVI(x, target, RAX);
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
            WriteVI(x, target, RAX);
        }

        // ------------------------------------------------------------------
        //  Branches
        // ------------------------------------------------------------------
        private static void ReadBranchVI(X64Emitter x, X64Reg dst, int reg)
        {
            ReadVI(x, dst, reg);
            if (reg == 0) return;
            if (_smartEmit)
            {
                // Reached only from the pair before it, which does not back this register
                // up: nothing can be in the backup for it.
                if (_smartBranchBackupReg != -2 && _smartBranchBackupReg != reg)
                    return;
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
                return;
            }
            x.CmpMem32Imm8(Reg.State, St.VIBackupCycles, 0);
            int expired = x.JleRel32Placeholder();
            x.Mov32(RDX, Reg.State, St.VIRegNumber);
            x.Cmp32Imm(RDX, reg);
            int different = x.JnzRel32Placeholder();
            x.Mov32(dst, Reg.State, St.VIOldValue);
            x.PatchRel32(expired, x.Position);
            x.PatchRel32(different, x.Position);
        }

        private static void EmitBranch(X64Emitter x, in VU1.VU_ICacheEntry p, int index)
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
                // Computed jumps use live VI. ReadBranchVI is intentionally reserved
                // for IBxx, whose compare operands observe the delayed VI backup.
                ReadVI(x, R8, p.L_IS);
                x.Shl32Imm(R8, 3);
                x.And32Imm(R8, 0x3FFF);
            }
            else
            {
                EmitCodeAddress(x, R8, ((index + 1 + p.L_IMM11) << 3) & 0x3FFF, 8);
            }

            if ((p.LowerIndex is L.ASM_LOWER_BAL or L.ASM_LOWER_JALR) && p.L_IT != 0)
            {
                // The link register holds the pair after the delay pair -- which, when
                // this branch sits in another branch's delay slot, is that branch's own
                // target rather than the next address in memory.
                EmitCodeAddress(x, RAX, index + 2, 1);
                x.CmpMem32Imm8(X64Reg.RSP, Reg.ScratchBranch, 0);
                int normalLink = x.JzRel32Placeholder();
                x.Mov32(RAX, X64Reg.RSP, Reg.ScratchTarget);
                x.Add32Imm(RAX, 8);
                x.Shr32Imm(RAX, 3);
                x.PatchRel32(normalLink, x.Position);
                WriteVI(x, p.L_IT, RAX);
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
