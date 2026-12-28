using Assembly = PX86.Gekko;

namespace PX86.GCEmulator.Gekko
{
    // One native instruction lowering route per decoded PowerPC opcode.
    // This matches the EE/IOP/N64 dispatch contract: an opcode is compiled by
    // its own emitter; it is never probed against unrelated instruction sets,
    // silently skipped, or sent to an interpreter handler.
    public sealed partial class X64Emitter
    {
        // One opcode. A declined opcode leaves no code, cold edge or FP-run
        // state behind: the block compiler then emits a native exit at its PC.
        public bool EmitChain(ref Assembly.ICacheEntry op, uint pc, int retiredBefore)
        {
            int start = length;
            bool runActive = fpRunActive, runUnknown = fpRunUnknown, runFprf = fpRunFprf, fprfKnown = fprfPendingKnown;
            bool fpEnabled = fpSectionEnabled, pairedEnabled = pairedSectionEnabled, pseChecked = pseSectionChecked;
            uint psqChecked = psqProven;
            bool feChecked = feGuarded, supervisor = supervisorChecked;
            bool comparisonCr = comparisonCrInEdx;
            int previousEax = eaxResult;
            bool previousCr0 = cr0ResultInEax;
            recordCr0Emitted = false;
            CachedGprSynced = false;
            bool closesFpRun = fpRunActive && EndsFpRun(in op);
            if (retiredBefore == 0) comparisonCrInEdx = false;
            if (closesFpRun)
            {
                EndFpRun();
                comparisonCrInEdx = false;
            }
            int primaryOpcode = (int)(op.Raw32 >> 26);
            bool forwardsEax = primaryOpcode is 7 or 10 or 11 or 12 or 13 or 14 or 15 or 20 or 21 or
                24 or 25 or 26 or 27 or 28 or 29 or >= 32 and <= 45 || op.Index is
                Assembly.OpIndexes.ASM_ADD or Assembly.OpIndexes.ASM_SUBF or
                Assembly.OpIndexes.ASM_AND or Assembly.OpIndexes.ASM_ANDC or
                Assembly.OpIndexes.ASM_OR or Assembly.OpIndexes.ASM_ORC or
                Assembly.OpIndexes.ASM_XOR or Assembly.OpIndexes.ASM_EQV or
                Assembly.OpIndexes.ASM_NAND or Assembly.OpIndexes.ASM_NOR or
                Assembly.OpIndexes.ASM_EXTSB or Assembly.OpIndexes.ASM_EXTSH or
                Assembly.OpIndexes.ASM_MULLW or Assembly.OpIndexes.ASM_NEG or
                Assembly.OpIndexes.ASM_CNTLZW or Assembly.OpIndexes.ASM_RLWNM or
                Assembly.OpIndexes.ASM_SRAW or Assembly.OpIndexes.ASM_SRAWI or
                Assembly.OpIndexes.ASM_SLW or Assembly.OpIndexes.ASM_SRW or
                Assembly.OpIndexes.ASM_CMP or Assembly.OpIndexes.ASM_CMPL or
                Assembly.OpIndexes.ASM_LBZX or Assembly.OpIndexes.ASM_LBZUX or
                Assembly.OpIndexes.ASM_LHZX or Assembly.OpIndexes.ASM_LHZUX or
                Assembly.OpIndexes.ASM_LHAX or Assembly.OpIndexes.ASM_LHAUX or
                Assembly.OpIndexes.ASM_LWZX or Assembly.OpIndexes.ASM_LWZUX or
                Assembly.OpIndexes.ASM_STBX or Assembly.OpIndexes.ASM_STBUX or
                Assembly.OpIndexes.ASM_STHX or Assembly.OpIndexes.ASM_STHUX or
                Assembly.OpIndexes.ASM_STWX or Assembly.OpIndexes.ASM_STWUX ||
                op.Index == Assembly.OpIndexes.ASM_MTSPR && op.SPR is Gekko.LR or Gekko.CTR;
            bool takesEax = forwardsEax || op.Index is
                Assembly.OpIndexes.ASM_LFS or Assembly.OpIndexes.ASM_LFSU or Assembly.OpIndexes.ASM_LFSX or
                Assembly.OpIndexes.ASM_LFSUX or Assembly.OpIndexes.ASM_LFD or Assembly.OpIndexes.ASM_LFDU or
                Assembly.OpIndexes.ASM_LFDX or Assembly.OpIndexes.ASM_LFDUX or Assembly.OpIndexes.ASM_PSQ_L or
                Assembly.OpIndexes.ASM_PSQ_LU or Assembly.OpIndexes.ASM_PSQ_LX or Assembly.OpIndexes.ASM_PSQ_LUX;
            eaxSource = takesEax && retiredBefore != 0 && !closesFpRun ? previousEax : -1;
            eaxResult = -1;
            if (retiredBefore == 0 || closesFpRun) cr0ResultInEax = false;
            if (EmitChainOp(ref op, pc, retiredBefore))
            {
                eaxSource = -1;
                if (!forwardsEax) eaxResult = -1;
                SettleHostFprs(JITx86_Gekko.FprWrites(in op));
                cr0ResultInEax = recordCr0Emitted;
                // Only the adjacent branch in this section may reuse EDX.
                // Any other instruction, label or FP-run closure discards it.
                comparisonCrInEdx = (op.Rd & 1) == 0 && op.Index is
                    Assembly.OpIndexes.ASM_CMP or Assembly.OpIndexes.ASM_CMPI or
                    Assembly.OpIndexes.ASM_CMPL or Assembly.OpIndexes.ASM_CMPLI;
                if (!JITx86_Gekko.FpCompareTraps && op.Index is Assembly.OpIndexes.ASM_FCMPO or Assembly.OpIndexes.ASM_FCMPU)
                {
                    comparisonCrInEdx = true;
                    comparisonFlagsAt = -1;
                }
                int destination = -1;
                bool known = false;
                uint value = 0;
                switch (op.Index)
                {
                    case Assembly.OpIndexes.ASM_ADDI:
                    case Assembly.OpIndexes.ASM_ADDIS:
                        destination = op.Rd;
                        known = op.Ra == 0 || (constantGprs & (1u << op.Ra)) != 0;
                        value = unchecked((op.Ra == 0 ? 0 : constantValues[op.Ra]) +
                            (uint)(op.Index == Assembly.OpIndexes.ASM_ADDI ? op.Displacement : op.Displacement << 16));
                        break;
                    case Assembly.OpIndexes.ASM_ORI:
                    case Assembly.OpIndexes.ASM_ORIS:
                    case Assembly.OpIndexes.ASM_XORI:
                    case Assembly.OpIndexes.ASM_XORIS:
                    case Assembly.OpIndexes.ASM_ANDI_:
                    case Assembly.OpIndexes.ASM_ANDIS_:
                        destination = op.Ra;
                        known = (constantGprs & (1u << op.Rd)) != 0;
                        uint immediate = op.Index is Assembly.OpIndexes.ASM_ORIS or Assembly.OpIndexes.ASM_XORIS or
                            Assembly.OpIndexes.ASM_ANDIS_ ? (uint)op.Immediate << 16 : op.Immediate;
                        value = op.Index is Assembly.OpIndexes.ASM_ORI or Assembly.OpIndexes.ASM_ORIS
                            ? constantValues[op.Rd] | immediate :
                            op.Index is Assembly.OpIndexes.ASM_XORI or Assembly.OpIndexes.ASM_XORIS
                            ? constantValues[op.Rd] ^ immediate : constantValues[op.Rd] & immediate;
                        break;
                    case Assembly.OpIndexes.ASM_RLWINM:
                        destination = op.Ra;
                        known = (constantGprs & (1u << op.Rd)) != 0;
                        value = System.Numerics.BitOperations.RotateLeft(constantValues[op.Rd], op.SH) & RotateMask(op.MB, op.ME);
                        break;
                    default:
                        // Keep known addresses through operations on other
                        // registers. The same decoded write mask governs the
                        // cached GPR and memory-group lifetime.
                        constantGprs &= ~JITx86_Gekko.GprWrites(in op);
                        break;
                }
                if (destination >= 0)
                {
                    constantGprs &= ~(1u << destination);
                    if (known) { constantValues[destination] = value; constantGprs |= 1u << destination; }
                }
                return true;
            }
            length = start;
            fpRunActive = runActive; fpRunUnknown = runUnknown; fpRunFprf = runFprf; fprfPendingKnown = fprfKnown;
            fpSectionEnabled = fpEnabled; pairedSectionEnabled = pairedEnabled; pseSectionChecked = pseChecked;
            psqProven = psqChecked;
            feGuarded = feChecked;
            supervisorChecked = supervisor;
            comparisonCrInEdx = comparisonCr;
            eaxSource = -1;
            eaxResult = previousEax;
            cr0ResultInEax = previousCr0;
            ForgetHostFprs();
            PruneColdEdges(start);
            return false;
        }

        // Operations that may execute inside an FP run (see X64Emitter.FpRun).
        // Everything else closes the run first: branches (their successor PC
        // lives in EAX), FPSCR readers/writers, host-rounding converters and
        // operations whose hot path calls the hardware layer.
        private static bool EndsFpRun(in Assembly.ICacheEntry op)
        {
            switch (op.Index)
            {
                case Assembly.OpIndexes.ASM_FCMPO:
                case Assembly.OpIndexes.ASM_FCMPU:
                case Assembly.OpIndexes.ASM_PS_CMPO0:
                case Assembly.OpIndexes.ASM_PS_CMPO1:
                case Assembly.OpIndexes.ASM_PS_CMPU0:
                case Assembly.OpIndexes.ASM_PS_CMPU1:
                    return JITx86_Gekko.FpCompareTraps;
                case Assembly.OpIndexes.ASM_FCTIWZ:
                    return op.Record != 0 || JITx86_Gekko.FpTrapMask != 0;
                case Assembly.OpIndexes.ASM_MCRFS:
                case Assembly.OpIndexes.ASM_MFFS:
                case Assembly.OpIndexes.ASM_MTFSB0:
                case Assembly.OpIndexes.ASM_MTFSB1:
                case Assembly.OpIndexes.ASM_MTFSF:
                case Assembly.OpIndexes.ASM_MTFSFI:
                case Assembly.OpIndexes.ASM_FCTIW:
                case Assembly.OpIndexes.ASM_LWARX:
                case Assembly.OpIndexes.ASM_STWCX_:
                case Assembly.OpIndexes.ASM_LSWI:
                case Assembly.OpIndexes.ASM_LSWX:
                case Assembly.OpIndexes.ASM_STSWI:
                case Assembly.OpIndexes.ASM_STSWX:
                case Assembly.OpIndexes.ASM_DCBI:
                case Assembly.OpIndexes.ASM_DCBZ:
                case Assembly.OpIndexes.ASM_DCBZ_L:
                case Assembly.OpIndexes.ASM_ECIWX:
                case Assembly.OpIndexes.ASM_ECOWX:
                case Assembly.OpIndexes.ASM_MFMSR:
                case Assembly.OpIndexes.ASM_MFSR:
                case Assembly.OpIndexes.ASM_MFSRIN:
                case Assembly.OpIndexes.ASM_MTMSR:
                case Assembly.OpIndexes.ASM_MTSR:
                case Assembly.OpIndexes.ASM_MTSRIN:
                case Assembly.OpIndexes.ASM_RFI:
                case Assembly.OpIndexes.ASM_SC:
                case Assembly.OpIndexes.ASM_TLBIE:
                case Assembly.OpIndexes.ASM_TLBSYNC:
                    return true;
                case Assembly.OpIndexes.ASM_MTSPR:
                    return !X86ControlFlowRules.IsNativeSprWrite(op.SPR);
                default:
                    return false;
            }
        }

        private bool EmitChainOp(ref Assembly.ICacheEntry op, uint pc, int retiredBefore)
        {
            switch (op.Index)
            {
                case Assembly.OpIndexes.ASM_ADD:
                case Assembly.OpIndexes.ASM_ADDC:
                case Assembly.OpIndexes.ASM_ADDE:
                case Assembly.OpIndexes.ASM_ADDI:
                case Assembly.OpIndexes.ASM_ADDIC:
                case Assembly.OpIndexes.ASM_ADDIC_:
                case Assembly.OpIndexes.ASM_ADDIS:
                case Assembly.OpIndexes.ASM_ADDME:
                case Assembly.OpIndexes.ASM_ADDZE:
                case Assembly.OpIndexes.ASM_AND:
                case Assembly.OpIndexes.ASM_ANDC:
                case Assembly.OpIndexes.ASM_ANDI_:
                case Assembly.OpIndexes.ASM_ANDIS_:
                case Assembly.OpIndexes.ASM_CNTLZW:
                case Assembly.OpIndexes.ASM_CRAND:
                case Assembly.OpIndexes.ASM_CRANDC:
                case Assembly.OpIndexes.ASM_CREQV:
                case Assembly.OpIndexes.ASM_CRNAND:
                case Assembly.OpIndexes.ASM_CRNOR:
                case Assembly.OpIndexes.ASM_CROR:
                case Assembly.OpIndexes.ASM_CRORC:
                case Assembly.OpIndexes.ASM_CRXOR:
                case Assembly.OpIndexes.ASM_DIVW:
                case Assembly.OpIndexes.ASM_DIVWU:
                case Assembly.OpIndexes.ASM_EQV:
                case Assembly.OpIndexes.ASM_EXTSB:
                case Assembly.OpIndexes.ASM_EXTSH:
                case Assembly.OpIndexes.ASM_MCRF:
                case Assembly.OpIndexes.ASM_MCRXR:
                case Assembly.OpIndexes.ASM_MTCRF:
                case Assembly.OpIndexes.ASM_MULHW:
                case Assembly.OpIndexes.ASM_MULHWU:
                case Assembly.OpIndexes.ASM_MULLI:
                case Assembly.OpIndexes.ASM_MULLW:
                case Assembly.OpIndexes.ASM_NAND:
                case Assembly.OpIndexes.ASM_NEG:
                case Assembly.OpIndexes.ASM_NOR:
                case Assembly.OpIndexes.ASM_OR:
                case Assembly.OpIndexes.ASM_ORC:
                case Assembly.OpIndexes.ASM_ORI:
                case Assembly.OpIndexes.ASM_ORIS:
                case Assembly.OpIndexes.ASM_RLWIMI:
                case Assembly.OpIndexes.ASM_RLWINM:
                case Assembly.OpIndexes.ASM_RLWNM:
                case Assembly.OpIndexes.ASM_SLW:
                case Assembly.OpIndexes.ASM_SRAW:
                case Assembly.OpIndexes.ASM_SRAWI:
                case Assembly.OpIndexes.ASM_SRW:
                case Assembly.OpIndexes.ASM_SUBF:
                case Assembly.OpIndexes.ASM_SUBFC:
                case Assembly.OpIndexes.ASM_SUBFE:
                case Assembly.OpIndexes.ASM_SUBFIC:
                case Assembly.OpIndexes.ASM_SUBFME:
                case Assembly.OpIndexes.ASM_SUBFZE:
                case Assembly.OpIndexes.ASM_XOR:
                case Assembly.OpIndexes.ASM_XORI:
                case Assembly.OpIndexes.ASM_XORIS:
                    return EmitInteger(ref op);
                case Assembly.OpIndexes.ASM_FABS:
                case Assembly.OpIndexes.ASM_FMR:
                case Assembly.OpIndexes.ASM_FNABS:
                case Assembly.OpIndexes.ASM_FNEG:
                case Assembly.OpIndexes.ASM_PS_ABS:
                case Assembly.OpIndexes.ASM_PS_MERGE00:
                case Assembly.OpIndexes.ASM_PS_MERGE01:
                case Assembly.OpIndexes.ASM_PS_MERGE10:
                case Assembly.OpIndexes.ASM_PS_MERGE11:
                case Assembly.OpIndexes.ASM_PS_MR:
                case Assembly.OpIndexes.ASM_PS_NABS:
                case Assembly.OpIndexes.ASM_PS_NEG:
                    return EmitFloatingMove(ref op, pc, retiredBefore);
                case Assembly.OpIndexes.ASM_MCRFS:
                case Assembly.OpIndexes.ASM_MFFS:
                case Assembly.OpIndexes.ASM_MTFSB0:
                case Assembly.OpIndexes.ASM_MTFSB1:
                case Assembly.OpIndexes.ASM_MTFSF:
                case Assembly.OpIndexes.ASM_MTFSFI:
                    return EmitFloatingStatus(ref op, pc, retiredBefore);
                case Assembly.OpIndexes.ASM_FCMPO:
                case Assembly.OpIndexes.ASM_FCMPU:
                case Assembly.OpIndexes.ASM_PS_CMPO0:
                case Assembly.OpIndexes.ASM_PS_CMPO1:
                case Assembly.OpIndexes.ASM_PS_CMPU0:
                case Assembly.OpIndexes.ASM_PS_CMPU1:
                    return EmitFloatingCompare(ref op, pc, retiredBefore);
                case Assembly.OpIndexes.ASM_FADD:
                case Assembly.OpIndexes.ASM_FADDS:
                case Assembly.OpIndexes.ASM_FDIV:
                case Assembly.OpIndexes.ASM_FDIVS:
                case Assembly.OpIndexes.ASM_FMADD:
                case Assembly.OpIndexes.ASM_FMADDS:
                case Assembly.OpIndexes.ASM_FMSUB:
                case Assembly.OpIndexes.ASM_FMSUBS:
                case Assembly.OpIndexes.ASM_FMUL:
                case Assembly.OpIndexes.ASM_FMULS:
                case Assembly.OpIndexes.ASM_FNMADD:
                case Assembly.OpIndexes.ASM_FNMADDS:
                case Assembly.OpIndexes.ASM_FNMSUB:
                case Assembly.OpIndexes.ASM_FNMSUBS:
                case Assembly.OpIndexes.ASM_FRES:
                case Assembly.OpIndexes.ASM_FRSP:
                case Assembly.OpIndexes.ASM_FRSQRTE:
                case Assembly.OpIndexes.ASM_FSEL:
                case Assembly.OpIndexes.ASM_FSQRT:
                case Assembly.OpIndexes.ASM_FSQRTS:
                case Assembly.OpIndexes.ASM_FSUB:
                case Assembly.OpIndexes.ASM_FSUBS:
                    return EmitFpArithmetic(ref op, pc, retiredBefore);
                case Assembly.OpIndexes.ASM_FCTIW:
                case Assembly.OpIndexes.ASM_FCTIWZ:
                    return EmitFpuInteger(ref op, pc, retiredBefore);
                case Assembly.OpIndexes.ASM_PS_ADD:
                case Assembly.OpIndexes.ASM_PS_DIV:
                case Assembly.OpIndexes.ASM_PS_MADD:
                case Assembly.OpIndexes.ASM_PS_MADDS0:
                case Assembly.OpIndexes.ASM_PS_MADDS1:
                case Assembly.OpIndexes.ASM_PS_MSUB:
                case Assembly.OpIndexes.ASM_PS_MUL:
                case Assembly.OpIndexes.ASM_PS_MULS0:
                case Assembly.OpIndexes.ASM_PS_MULS1:
                case Assembly.OpIndexes.ASM_PS_NMADD:
                case Assembly.OpIndexes.ASM_PS_NMSUB:
                case Assembly.OpIndexes.ASM_PS_RES:
                case Assembly.OpIndexes.ASM_PS_RSQRTE:
                case Assembly.OpIndexes.ASM_PS_SEL:
                case Assembly.OpIndexes.ASM_PS_SUB:
                case Assembly.OpIndexes.ASM_PS_SUM0:
                case Assembly.OpIndexes.ASM_PS_SUM1:
                    return EmitPairedArithmetic(ref op, pc, retiredBefore);
                case Assembly.OpIndexes.ASM_PSQ_L:
                case Assembly.OpIndexes.ASM_PSQ_LU:
                case Assembly.OpIndexes.ASM_PSQ_LUX:
                case Assembly.OpIndexes.ASM_PSQ_LX:
                case Assembly.OpIndexes.ASM_PSQ_ST:
                case Assembly.OpIndexes.ASM_PSQ_STU:
                case Assembly.OpIndexes.ASM_PSQ_STUX:
                case Assembly.OpIndexes.ASM_PSQ_STX:
                    return EmitQuantized(ref op, pc, retiredBefore);
                case Assembly.OpIndexes.ASM_LFD:
                case Assembly.OpIndexes.ASM_LFDU:
                case Assembly.OpIndexes.ASM_LFDUX:
                case Assembly.OpIndexes.ASM_LFDX:
                case Assembly.OpIndexes.ASM_LFS:
                case Assembly.OpIndexes.ASM_LFSU:
                case Assembly.OpIndexes.ASM_LFSUX:
                case Assembly.OpIndexes.ASM_LFSX:
                case Assembly.OpIndexes.ASM_STFD:
                case Assembly.OpIndexes.ASM_STFDU:
                case Assembly.OpIndexes.ASM_STFDUX:
                case Assembly.OpIndexes.ASM_STFDX:
                case Assembly.OpIndexes.ASM_STFIWX:
                case Assembly.OpIndexes.ASM_STFS:
                case Assembly.OpIndexes.ASM_STFSU:
                case Assembly.OpIndexes.ASM_STFSUX:
                case Assembly.OpIndexes.ASM_STFSX:
                    return EmitFloatingMemory(ref op, pc, retiredBefore);
                case Assembly.OpIndexes.ASM_B:
                case Assembly.OpIndexes.ASM_BC:
                case Assembly.OpIndexes.ASM_BCCTR:
                case Assembly.OpIndexes.ASM_BCLR:
                    return EmitBranch(ref op, pc, retiredBefore);
                case Assembly.OpIndexes.ASM_CMP:
                case Assembly.OpIndexes.ASM_CMPI:
                case Assembly.OpIndexes.ASM_CMPL:
                case Assembly.OpIndexes.ASM_CMPLI:
                    return EmitComparison(ref op, pc, retiredBefore);
                case Assembly.OpIndexes.ASM_DCBF:
                case Assembly.OpIndexes.ASM_DCBST:
                case Assembly.OpIndexes.ASM_DCBT:
                case Assembly.OpIndexes.ASM_DCBTST:
                case Assembly.OpIndexes.ASM_EIEIO:
                case Assembly.OpIndexes.ASM_ICBI:
                case Assembly.OpIndexes.ASM_ISYNC:
                case Assembly.OpIndexes.ASM_MFCR:
                case Assembly.OpIndexes.ASM_MFSPR:
                case Assembly.OpIndexes.ASM_MFTB:
                case Assembly.OpIndexes.ASM_MTSPR:
                case Assembly.OpIndexes.ASM_SYNC:
                    // SPR values with MMU, DEC, DMA or privilege side
                    // effects cross the hardware boundary, not an interpreter.
                    return EmitSpecial(ref op, pc, retiredBefore) || EmitHardware(ref op, pc, retiredBefore);
                case Assembly.OpIndexes.ASM_TW:
                case Assembly.OpIndexes.ASM_TWI:
                    return EmitTrap(ref op, pc, retiredBefore);
                case Assembly.OpIndexes.ASM_LMW:
                case Assembly.OpIndexes.ASM_STMW:
                    return EmitMultipleMemory(ref op, pc, retiredBefore);
                case Assembly.OpIndexes.ASM_LWARX:
                case Assembly.OpIndexes.ASM_STWCX_:
                    return EmitAtomic(ref op, pc, retiredBefore);
                case Assembly.OpIndexes.ASM_LSWI:
                case Assembly.OpIndexes.ASM_LSWX:
                case Assembly.OpIndexes.ASM_STSWI:
                case Assembly.OpIndexes.ASM_STSWX:
                    return EmitStringMemory(ref op, pc, retiredBefore);
                case Assembly.OpIndexes.ASM_LBZ:
                case Assembly.OpIndexes.ASM_LBZU:
                case Assembly.OpIndexes.ASM_LBZUX:
                case Assembly.OpIndexes.ASM_LBZX:
                case Assembly.OpIndexes.ASM_LHA:
                case Assembly.OpIndexes.ASM_LHAU:
                case Assembly.OpIndexes.ASM_LHAUX:
                case Assembly.OpIndexes.ASM_LHAX:
                case Assembly.OpIndexes.ASM_LHBRX:
                case Assembly.OpIndexes.ASM_LHZ:
                case Assembly.OpIndexes.ASM_LHZU:
                case Assembly.OpIndexes.ASM_LHZUX:
                case Assembly.OpIndexes.ASM_LHZX:
                case Assembly.OpIndexes.ASM_LWBRX:
                case Assembly.OpIndexes.ASM_LWZ:
                case Assembly.OpIndexes.ASM_LWZU:
                case Assembly.OpIndexes.ASM_LWZUX:
                case Assembly.OpIndexes.ASM_LWZX:
                case Assembly.OpIndexes.ASM_STB:
                case Assembly.OpIndexes.ASM_STBU:
                case Assembly.OpIndexes.ASM_STBUX:
                case Assembly.OpIndexes.ASM_STBX:
                case Assembly.OpIndexes.ASM_STH:
                case Assembly.OpIndexes.ASM_STHBRX:
                case Assembly.OpIndexes.ASM_STHU:
                case Assembly.OpIndexes.ASM_STHUX:
                case Assembly.OpIndexes.ASM_STHX:
                case Assembly.OpIndexes.ASM_STW:
                case Assembly.OpIndexes.ASM_STWBRX:
                case Assembly.OpIndexes.ASM_STWU:
                case Assembly.OpIndexes.ASM_STWUX:
                case Assembly.OpIndexes.ASM_STWX:
                    return EmitMemory(ref op, pc, retiredBefore);
                case Assembly.OpIndexes.ASM_MFMSR:
                case Assembly.OpIndexes.ASM_DCBI:
                case Assembly.OpIndexes.ASM_TLBSYNC:
                    return EmitSpecial(ref op, pc, retiredBefore);
                case Assembly.OpIndexes.ASM_DCBZ:
                    return EmitCacheBlock(ref op, pc, retiredBefore);
                case Assembly.OpIndexes.ASM_DCBZ_L:
                case Assembly.OpIndexes.ASM_ECIWX:
                case Assembly.OpIndexes.ASM_ECOWX:
                case Assembly.OpIndexes.ASM_MFSR:
                case Assembly.OpIndexes.ASM_MFSRIN:
                case Assembly.OpIndexes.ASM_MTSR:
                case Assembly.OpIndexes.ASM_MTSRIN:
                case Assembly.OpIndexes.ASM_SC:
                case Assembly.OpIndexes.ASM_TLBIE:
                    return EmitHardware(ref op, pc, retiredBefore);
                case Assembly.OpIndexes.ASM_MTMSR:
                    return EmitMoveToMsr(ref op, pc, retiredBefore);
                case Assembly.OpIndexes.ASM_RFI:
                    return EmitReturnFromInterrupt(ref op, pc, retiredBefore);
                default:
                    return false;
            }
        }
    }
}
