using Assembly = PX86.Gekko;

namespace PX86.GCEmulator.Gekko
{
    // GPR effects of decoded PowerPC instructions for the block's cached GPR
    // (X64Emitter.CachedGpr), memory groups and constant propagation. An
    // unclassified instruction may write every GPR. Reads rank candidates.
    public static unsafe partial class JITx86_Gekko
    {
        internal static uint GprWrites(in Assembly.ICacheEntry op)
        {
            int primary = (int)(op.Raw32 >> 26);
            switch (primary)
            {
                case 7: case 8: case 12: case 13: case 14: case 15:          // mulli subfic addic(.) addi(s)
                    return 1u << op.Rd;
                case 20: case 21: case 23:                                    // rlwimi rlwinm rlwnm
                case 24: case 25: case 26: case 27: case 28: case 29:         // ori(s) xori(s) andi(s).
                    return 1u << op.Ra;
                case 3: case 10: case 11: case 16: case 18: case 19:          // twi cmp(l)i bc b CR/branch/rfi/isync
                case 59: case 63:                                             // FP arithmetic
                case 47:                                                      // stmw
                case 36: case 38: case 44:                                    // stw stb sth
                case 48: case 50: case 52: case 54:                           // lfs lfd stfs stfd
                case 56: case 60:                                             // psq_l psq_st
                    return 0;
                case 32: case 34: case 40: case 42:                           // lwz lbz lhz lha
                    return 1u << op.Rd;
                case 33: case 35: case 41: case 43:                           // update loads
                    return (1u << op.Rd) | (1u << op.Ra);
                case 37: case 39: case 45:                                    // update stores
                case 49: case 51: case 53: case 55:                           // FP update forms
                case 57: case 61:                                             // psq_lu psq_stu
                    return 1u << op.Ra;
                case 46:                                                      // lmw rD..r31
                    return uint.MaxValue << op.Rd;
                case 4:
                    // Paired arithmetic names FPRs, not GPRs. Only the
                    // indexed update memory forms change their address GPR.
                    if (op.Index is Assembly.OpIndexes.ASM_PSQ_LUX or Assembly.OpIndexes.ASM_PSQ_STUX)
                        return 1u << op.Ra;
                    if (op.Index is Assembly.OpIndexes.ASM_PSQ_LX or Assembly.OpIndexes.ASM_PSQ_STX or
                        Assembly.OpIndexes.ASM_DCBZ_L or >= Assembly.OpIndexes.ASM_PS_ABS and <= Assembly.OpIndexes.ASM_PS_SUM1)
                        return 0;
                    return uint.MaxValue;
                case 31:
                    switch (op.Index)
                    {
                        case Assembly.OpIndexes.ASM_ADD: case Assembly.OpIndexes.ASM_ADDC: case Assembly.OpIndexes.ASM_ADDE:
                        case Assembly.OpIndexes.ASM_ADDME: case Assembly.OpIndexes.ASM_ADDZE:
                        case Assembly.OpIndexes.ASM_DIVW: case Assembly.OpIndexes.ASM_DIVWU:
                        case Assembly.OpIndexes.ASM_MULHW: case Assembly.OpIndexes.ASM_MULHWU: case Assembly.OpIndexes.ASM_MULLW:
                        case Assembly.OpIndexes.ASM_NEG: case Assembly.OpIndexes.ASM_SUBF: case Assembly.OpIndexes.ASM_SUBFC:
                        case Assembly.OpIndexes.ASM_SUBFE: case Assembly.OpIndexes.ASM_SUBFME: case Assembly.OpIndexes.ASM_SUBFZE:
                        case Assembly.OpIndexes.ASM_ECIWX: case Assembly.OpIndexes.ASM_LBZX: case Assembly.OpIndexes.ASM_LHAX:
                        case Assembly.OpIndexes.ASM_LHBRX: case Assembly.OpIndexes.ASM_LHZX: case Assembly.OpIndexes.ASM_LWARX:
                        case Assembly.OpIndexes.ASM_LWBRX: case Assembly.OpIndexes.ASM_LWZX:
                        case Assembly.OpIndexes.ASM_MFCR: case Assembly.OpIndexes.ASM_MFMSR: case Assembly.OpIndexes.ASM_MFSPR:
                        case Assembly.OpIndexes.ASM_MFSR: case Assembly.OpIndexes.ASM_MFSRIN: case Assembly.OpIndexes.ASM_MFTB:
                            return 1u << op.Rd;
                        case Assembly.OpIndexes.ASM_AND: case Assembly.OpIndexes.ASM_ANDC: case Assembly.OpIndexes.ASM_CNTLZW:
                        case Assembly.OpIndexes.ASM_EQV: case Assembly.OpIndexes.ASM_EXTSB: case Assembly.OpIndexes.ASM_EXTSH:
                        case Assembly.OpIndexes.ASM_NAND: case Assembly.OpIndexes.ASM_NOR: case Assembly.OpIndexes.ASM_OR:
                        case Assembly.OpIndexes.ASM_ORC: case Assembly.OpIndexes.ASM_SLW: case Assembly.OpIndexes.ASM_SRAW:
                        case Assembly.OpIndexes.ASM_SRAWI: case Assembly.OpIndexes.ASM_SRW: case Assembly.OpIndexes.ASM_XOR:
                        case Assembly.OpIndexes.ASM_STBUX: case Assembly.OpIndexes.ASM_STHUX: case Assembly.OpIndexes.ASM_STWUX:
                        case Assembly.OpIndexes.ASM_LFDUX: case Assembly.OpIndexes.ASM_LFSUX:
                        case Assembly.OpIndexes.ASM_STFDUX: case Assembly.OpIndexes.ASM_STFSUX:
                            return 1u << op.Ra;
                        case Assembly.OpIndexes.ASM_LBZUX: case Assembly.OpIndexes.ASM_LHAUX:
                        case Assembly.OpIndexes.ASM_LHZUX: case Assembly.OpIndexes.ASM_LWZUX:
                            return (1u << op.Rd) | (1u << op.Ra);
                        case Assembly.OpIndexes.ASM_CMP: case Assembly.OpIndexes.ASM_CMPL:
                        case Assembly.OpIndexes.ASM_DCBF: case Assembly.OpIndexes.ASM_DCBI: case Assembly.OpIndexes.ASM_DCBST:
                        case Assembly.OpIndexes.ASM_DCBT: case Assembly.OpIndexes.ASM_DCBTST: case Assembly.OpIndexes.ASM_DCBZ:
                        case Assembly.OpIndexes.ASM_ECOWX: case Assembly.OpIndexes.ASM_EIEIO: case Assembly.OpIndexes.ASM_ICBI:
                        case Assembly.OpIndexes.ASM_LFDX: case Assembly.OpIndexes.ASM_LFSX:
                        case Assembly.OpIndexes.ASM_MCRXR: case Assembly.OpIndexes.ASM_MTCRF: case Assembly.OpIndexes.ASM_MTMSR:
                        case Assembly.OpIndexes.ASM_MTSPR: case Assembly.OpIndexes.ASM_MTSR: case Assembly.OpIndexes.ASM_MTSRIN:
                        case Assembly.OpIndexes.ASM_STBX: case Assembly.OpIndexes.ASM_STFDX: case Assembly.OpIndexes.ASM_STFIWX:
                        case Assembly.OpIndexes.ASM_STFSX: case Assembly.OpIndexes.ASM_STHBRX: case Assembly.OpIndexes.ASM_STHX:
                        case Assembly.OpIndexes.ASM_STSWI: case Assembly.OpIndexes.ASM_STSWX: case Assembly.OpIndexes.ASM_STWBRX:
                        case Assembly.OpIndexes.ASM_STWCX_: case Assembly.OpIndexes.ASM_STWX:
                        case Assembly.OpIndexes.ASM_SYNC: case Assembly.OpIndexes.ASM_TLBIE: case Assembly.OpIndexes.ASM_TLBSYNC:
                        case Assembly.OpIndexes.ASM_TW:
                            return 0;
                        default: // String loads can wrap through every GPR.
                            return uint.MaxValue;
                    }
                default:
                    return uint.MaxValue;
            }
        }

        // Source GPRs (approximate; ranking only).
        private static uint GprReads(in Assembly.ICacheEntry op)
        {
            int primary = (int)(op.Raw32 >> 26);
            uint ra = op.Ra == 0 ? 0 : 1u << op.Ra;
            switch (primary)
            {
                case 7: case 8: case 10: case 11: case 12: case 13: case 14: case 15:
                case 32: case 33: case 34: case 35: case 40: case 41: case 42: case 43:
                case 46: case 48: case 49: case 50: case 51: case 52: case 53: case 54: case 55:
                case 56: case 57: case 60: case 61:
                    return ra;
                case 36: case 37: case 38: case 39: case 44: case 45:
                    return ra | (1u << op.Rd);
                case 21: case 24: case 25: case 26: case 27: case 28: case 29:
                    return 1u << op.Rd;
                case 20: return (1u << op.Rd) | (1u << op.Ra);
                case 23: return (1u << op.Rd) | (1u << op.Rb);
                case 31:
                {
                    uint reads = ra | (1u << op.Rb);
                    // Logical/shift/store forms read RS (the Rd field).
                    if ((GprWrites(in op) & (1u << op.Rd)) == 0 || op.Rd == op.Ra) reads |= 1u << op.Rd;
                    return reads;
                }
                default: return 0;
            }
        }

        // The block's cached GPR: the most read guest register, counting
        // instructions inside a local loop four times, less its writes (each
        // write also stores the bank). None below a minimum benefit.
        internal static int ChooseCachedGpr(X86BlockScanner.Block scan, int span)
        {
            int* score = stackalloc int[32];
            for (int r = 0; r < 32; r++) score[r] = 0;
            int* weight = stackalloc int[span];
            for (int i = 0; i < span; i++) weight[i] = 1;
            for (int i = 0; i < span; i++)
            {
                ref readonly Assembly.ICacheEntry op = ref scan.Instructions[i];
                if (op.Index is not (Assembly.OpIndexes.ASM_B or Assembly.OpIndexes.ASM_BC)) continue;
                int target = scan.IndexOf(X86ControlFlowRules.DirectTarget(scan.Addresses[i], in op));
                if (target < 0 || target > i) continue;
                for (int j = target; j <= i; j++) weight[j] = 4;
            }
            for (int i = 0; i < span; i++)
            {
                if (!scan.Retained[i]) continue;
                ref readonly Assembly.ICacheEntry op = ref scan.Instructions[i];
                uint reads = GprReads(in op), writes = GprWrites(in op);
                if (writes == uint.MaxValue) writes = 0;   // unclassified: no ranking signal
                for (int r = 0; r < 32; r++)
                {
                    if ((reads & (1u << r)) != 0) score[r] += 2 * weight[i];
                    if ((writes & (1u << r)) != 0) score[r] -= weight[i];
                }
            }
            int best = -1, bestScore = 5;
            for (int r = 0; r < 32; r++)
                if (score[r] > bestScore) { best = r; bestScore = score[r]; }
            return best;
        }
    }
}
