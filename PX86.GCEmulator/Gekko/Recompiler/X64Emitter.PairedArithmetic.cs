using System.Runtime.Intrinsics.X86;
using Assembly = PX86.Gekko;

namespace PX86.GCEmulator.Gekko
{
    public sealed partial class X64Emitter
    {
        private bool EmitPairedArithmetic(ref Assembly.ICacheEntry op, uint pc, int retiredBefore)
        {
            switch (op.Index)
            {
                case Assembly.OpIndexes.ASM_PS_ADD:
                case Assembly.OpIndexes.ASM_PS_SUB:
                case Assembly.OpIndexes.ASM_PS_MUL:
                case Assembly.OpIndexes.ASM_PS_DIV:
                case Assembly.OpIndexes.ASM_PS_MADD:
                case Assembly.OpIndexes.ASM_PS_MSUB:
                case Assembly.OpIndexes.ASM_PS_NMADD:
                case Assembly.OpIndexes.ASM_PS_NMSUB:
                case Assembly.OpIndexes.ASM_PS_MADDS0:
                case Assembly.OpIndexes.ASM_PS_MADDS1:
                case Assembly.OpIndexes.ASM_PS_MULS0:
                case Assembly.OpIndexes.ASM_PS_MULS1:
                case Assembly.OpIndexes.ASM_PS_SEL:
                case Assembly.OpIndexes.ASM_PS_RES:
                case Assembly.OpIndexes.ASM_PS_RSQRTE:
                case Assembly.OpIndexes.ASM_PS_SUM0:
                case Assembly.OpIndexes.ASM_PS_SUM1:
                    break;
                default: return false;
            }
            EmitFpAccess(pc, retiredBefore, true);
            BeginFpRun(pc, retiredBefore);
            if (EmitPairedPacked(ref op, pc, retiredBefore)) return true;
            bool summed = op.Index is Assembly.OpIndexes.ASM_PS_SUM0 or Assembly.OpIndexes.ASM_PS_SUM1;
            for (int lane = 0; lane < 2; lane++)
            {
                // XMM4 and XMM5 hold results until both source lanes are read.
                if (summed && ((op.Index == Assembly.OpIndexes.ASM_PS_SUM0 && lane == 1) ||
                               (op.Index == Assembly.OpIndexes.ASM_PS_SUM1 && lane == 0)))
                {
                    EmitFprXmm(lane == 0 ? 4 : 5, op.FC, lane * 8);
                    continue;
                }
                EmitFprXmm(0, op.Ra, summed ? 0 : lane * 8);
                EmitFprXmm(1, op.Rb, summed ? 8 : lane * 8);
                int clane = op.Index is Assembly.OpIndexes.ASM_PS_MADDS0 or Assembly.OpIndexes.ASM_PS_MULS0 ? 0 :
                            op.Index is Assembly.OpIndexes.ASM_PS_MADDS1 or Assembly.OpIndexes.ASM_PS_MULS1 ? 8 : lane * 8;
                EmitFprXmm(2, op.FC, clane);
                switch (op.Index)
                {
                    case Assembly.OpIndexes.ASM_PS_ADD:
                    case Assembly.OpIndexes.ASM_PS_SUM0:
                    case Assembly.OpIndexes.ASM_PS_SUM1:
                        EmitFpMath(0x58, 0, 1); break;
                    case Assembly.OpIndexes.ASM_PS_SUB:
                        EmitFpMath(0x5c, 0, 1); break;
                    case Assembly.OpIndexes.ASM_PS_DIV:
                        EmitFpMath(0x5e, 0, 1); break;
                    case Assembly.OpIndexes.ASM_PS_MUL:
                    case Assembly.OpIndexes.ASM_PS_MULS0:
                    case Assembly.OpIndexes.ASM_PS_MULS1:
                        EmitFpMath(0x59, 0, 2); break;
                    case Assembly.OpIndexes.ASM_PS_MADD:
                    case Assembly.OpIndexes.ASM_PS_MSUB:
                    case Assembly.OpIndexes.ASM_PS_NMADD:
                    case Assembly.OpIndexes.ASM_PS_NMSUB:
                    case Assembly.OpIndexes.ASM_PS_MADDS0:
                    case Assembly.OpIndexes.ASM_PS_MADDS1:
                        // FMA hosts use EmitPairedPacked above.
                        EmitFpMath(0x59, 0, 2);
                        if (op.Index is Assembly.OpIndexes.ASM_PS_MSUB or Assembly.OpIndexes.ASM_PS_NMSUB)
                            EmitFpMath(0x5c, 0, 1);
                        else EmitFpMath(0x58, 0, 1);
                        if (op.Index is Assembly.OpIndexes.ASM_PS_NMADD or Assembly.OpIndexes.ASM_PS_NMSUB)
                            EmitNegateXmm(0);
                        break;
                    case Assembly.OpIndexes.ASM_PS_SEL:
                        Bytes(0x66, 0x0f, 0x57, 0xdb); // xorpd xmm3,xmm3
                        Bytes(0x66, 0x0f, 0x2e, 0xc3); // ucomisd xmm0,xmm3
                        int negative = Near(0x82), unordered = Near(0x8a);
                        Bytes(0x66, 0x0f, 0x28, 0xc2); // movapd xmm0,xmm2
                        int selected = LongJump();
                        Patch(negative, length); Patch(unordered, length);
                        Bytes(0x66, 0x0f, 0x28, 0xc1); // movapd xmm0,xmm1
                        Patch(selected, length);
                        break;
                    case Assembly.OpIndexes.ASM_PS_RES:
                        // Reciprocal: use x64 division, then round to a single.
                        Bytes(0x41, 0xb9); Dword(0x3ff00000);
                        Bytes(0x66, 0x49, 0x0f, 0x6e, 0xc1); // movq xmm0,r9
                        Bytes(0x66, 0x0f, 0x73, 0xf0, 32); // psllq xmm0,32
                        EmitFpMath(0x5e, 0, 1);
                        break;
                    case Assembly.OpIndexes.ASM_PS_RSQRTE:
                        Bytes(0xf2, 0x0f, 0x51, 0xc1); // sqrtsd xmm0,xmm1
                        Bytes(0x41, 0xb9); Dword(0x3ff00000);
                        Bytes(0x66, 0x49, 0x0f, 0x6e, 0xc9); // movq xmm1,r9
                        Bytes(0x66, 0x0f, 0x73, 0xf1, 32); // psllq xmm1,32
                        EmitFpMath(0x5e, 1, 0);
                        Bytes(0x66, 0x0f, 0x28, 0xc1);
                        break;
                }
                if (op.Index is not (Assembly.OpIndexes.ASM_PS_SEL))
                    EmitRoundToSingle(0);
                Bytes(0x66, 0x0f, 0x28, (byte)(0xe0 | (lane << 3))); // movapd xmm4/5,xmm0
            }
            if (op.Index is not Assembly.OpIndexes.ASM_PS_SEL)
                StashFprf(4);
            EmitFpEnabledExceptionInRun(op.Index, pc, retiredBefore);
            // Both results are ready: publish one complete FPR for the next
            // paired operation instead of two stores it cannot forward from.
            Bytes(0x66, 0x0f, 0x14, 0xe5); // unpcklpd xmm4,xmm5
            Bytes(0x66, 0x0f, 0x11, 0xa1); Dword(128 + op.Rd * 16); // movupd [FPR],xmm4
            if (op.Record != 0)
            {
                EndFpRun();
                EmitRecordCr1FromFpscr();
            }
            return true;
        }

        // Compile-time forwarding to a later PSQ_ST in this CFG section.
        // XMM4 retains the rounded singles; architectural FPR writes still
        // go through to the bank. Only integer register operations may intervene.
        internal uint ForwardPairedStorePc = uint.MaxValue;
        private int pairedStoreFpr = -1;
        private uint pairedStorePc;

        // Consecutive packed operations may alternate two accumulators.
        // XMM1 and XMM2 hold the factors. XMM4 belongs to PSQ_ST.
        private int pairedXmm0 = -1, pairedXmm3 = -1;
        private uint pairedNextPc;
        internal bool NextPairedResult;

        // Both lanes in one packed operation: identical per-lane IEEE results,
        // rounding and MXCSR flags as the scalar passes. Packed FMA uses the
        // same host feature gate and operand order as the existing scalar FMA.
        private bool EmitPairedPacked(ref Assembly.ICacheEntry op, uint pc, int retiredBefore)
        {
            int a = 128 + op.Ra * 16, b = 128 + op.Rb * 16, c = 128 + op.FC * 16;
            bool fused = op.Index is Assembly.OpIndexes.ASM_PS_MADD or Assembly.OpIndexes.ASM_PS_MSUB or
                Assembly.OpIndexes.ASM_PS_NMADD or Assembly.OpIndexes.ASM_PS_NMSUB or
                Assembly.OpIndexes.ASM_PS_MADDS0 or Assembly.OpIndexes.ASM_PS_MADDS1;
            if (pc != pairedNextPc) pairedXmm0 = pairedXmm3 = -1;
            int result = 0;
            if (fused)
            {
                if (!Fma.IsSupported) return false;
                bool subtract = op.Index is Assembly.OpIndexes.ASM_PS_MSUB or Assembly.OpIndexes.ASM_PS_NMSUB;
                bool negate = op.Index is Assembly.OpIndexes.ASM_PS_NMADD or Assembly.OpIndexes.ASM_PS_NMSUB;
                // Match the scalar FMA operand order: B + A*C. Both lanes
                // keep their original NaN operands and fused rounding.
                if (pairedXmm3 == op.Rb) result = 3;
                else if (pairedXmm0 != op.Rb)
                {
                    if (pairedXmm0 >= 0 && pairedXmm3 < 0) result = 3;
                    Bytes(0x66, 0x0f, 0x10, (byte)(0x81 | result << 3)); Dword(b);
                }
                byte destination = (byte)(result << 3);
                Bytes(0x66, 0x0f, 0x10, 0x89); Dword(a); // movupd xmm1,[A]
                if (subtract) { Bytes(0x66, 0x0f, 0x57, (byte)(0x05 | destination)); RipConstant(DoubleSigns); }
                if (op.Index is Assembly.OpIndexes.ASM_PS_MADDS0 or Assembly.OpIndexes.ASM_PS_MADDS1)
                {
                    Bytes(0xf2, 0x0f, 0x12, 0x91); // movddup xmm2,[C lane]
                    Dword(c + (op.Index == Assembly.OpIndexes.ASM_PS_MADDS1 ? 8 : 0));
                    Bytes(0xc4, 0xe2, 0xf1, 0xb8, (byte)(0xc2 | destination)); // vfmadd231pd result,xmm1,xmm2
                }
                else
                {
                    Bytes(0xc4, 0xe2, 0xf1, 0xb8, (byte)(0x81 | destination)); Dword(c); // vfmadd231pd result,xmm1,[C]
                }
                if (negate) { Bytes(0x66, 0x0f, 0x57, (byte)(0x05 | destination)); RipConstant(DoubleSigns); }
            }
            else
            {
                byte opcode;
                int second;
                switch (op.Index)
                {
                    case Assembly.OpIndexes.ASM_PS_ADD: opcode = 0x58; second = b; break;
                    case Assembly.OpIndexes.ASM_PS_SUB: opcode = 0x5c; second = b; break;
                    case Assembly.OpIndexes.ASM_PS_DIV: opcode = 0x5e; second = b; break;
                    case Assembly.OpIndexes.ASM_PS_MUL: opcode = 0x59; second = c; break;
                    case Assembly.OpIndexes.ASM_PS_MULS0: opcode = 0x59; second = -1; break;
                    case Assembly.OpIndexes.ASM_PS_MULS1: opcode = 0x59; second = -2; break;
                    default: return false;
                }
                if (pairedXmm0 != op.Ra)
                {
                    Bytes(0x66, 0x0f, 0x10, 0x81); Dword(a); // movupd xmm0,[A]
                }
                if (second >= 0 && Avx.IsSupported)
                {
                    // VEX packed arithmetic accepts unaligned register banks.
                    Bytes(0xc5, 0xf9, opcode, 0x81); Dword(second);
                }
                else
                {
                    if (second >= 0) { Bytes(0x66, 0x0f, 0x10, 0x89); Dword(second); }
                    else if (Sse3.IsSupported)
                    {
                        Bytes(0xf2, 0x0f, 0x12, 0x89); Dword(c + (second == -2 ? 8 : 0)); // movddup xmm1,[C lane]
                    }
                    else
                    {
                        Bytes(0xf2, 0x0f, 0x10, 0x89); Dword(c + (second == -2 ? 8 : 0));
                        Bytes(0x66, 0x0f, 0x14, 0xc9);
                    }
                    Bytes(0x66, 0x0f, opcode, 0xc1);
                }
            }
            // Preserve the single rounding after every instruction, even
            // when the next fused operation takes B directly from this result.
            byte lanes = (byte)(0xc0 | result << 3 | result);
            Bytes(0x66, 0x0f, 0x5a, lanes); // cvtpd2ps
            if (ForwardPairedStorePc != uint.MaxValue && op.Record == 0 && !FpOperationTraps(op.Index))
            {
                Bytes(0x66, 0x0f, 0x6f, (byte)(0xe0 | result)); // movdqa xmm4,result
                pairedStoreFpr = 128 + op.Rd * 16;
                pairedStorePc = ForwardPairedStorePc;
            }
            Bytes(0x0f, 0x5a, lanes); // cvtps2pd
            if (!NextPairedResult) StashFprf(result);
            EmitFpEnabledExceptionInRun(op.Index, pc, retiredBefore);
            Bytes(0x66, 0x0f, 0x11, (byte)(0x81 | result << 3)); Dword(128 + op.Rd * 16);
            if (pairedXmm0 == op.Rd) pairedXmm0 = -1;
            if (pairedXmm3 == op.Rd) pairedXmm3 = -1;
            if (result == 0) pairedXmm0 = op.Rd;
            else pairedXmm3 = op.Rd;
            pairedNextPc = unchecked(pc + 4);
            if (op.Record != 0)
            {
                EndFpRun();
                EmitRecordCr1FromFpscr();
            }
            return true;
        }
    }
}
