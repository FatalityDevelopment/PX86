using Assembly = PX86.Gekko;

namespace PX86.GCEmulator.Gekko
{
    // Control flow is defined by the Gekko ISA, not by the MIPS delay-slot rules.
    // A basic block never contains an instruction after a terminal operation.
    public static class X86ControlFlowRules
    {
        public static bool IsBranch(int index) => index is
            Assembly.OpIndexes.ASM_B or Assembly.OpIndexes.ASM_BC or
            Assembly.OpIndexes.ASM_BCLR or Assembly.OpIndexes.ASM_BCCTR or
            Assembly.OpIndexes.ASM_RFI;

        public static bool IsTerminal(int index) => IsBranch(index) || index is
            Assembly.OpIndexes.ASM_SC or
            Assembly.OpIndexes.ASM_MFSR or
            Assembly.OpIndexes.ASM_MFSRIN or Assembly.OpIndexes.ASM_ECIWX or
            Assembly.OpIndexes.ASM_ECOWX or Assembly.OpIndexes.ASM_DCBI or
            Assembly.OpIndexes.ASM_MTSR or Assembly.OpIndexes.ASM_MTSRIN or
            Assembly.OpIndexes.ASM_MTSPR or Assembly.OpIndexes.ASM_ISYNC or
            Assembly.OpIndexes.ASM_DCBZ or Assembly.OpIndexes.ASM_DCBZ_L or
            Assembly.OpIndexes.ASM_ICBI or Assembly.OpIndexes.ASM_TLBIE or
            Assembly.OpIndexes.ASM_TLBSYNC;

        // Most SPR writes are ordinary architectural register moves. Only
        // writes that can change time-base, decrementer, MMU translation,
        // locked-cache DMA, or write-protected SPRs need a hardware boundary.
        // Keep this rule shared with the compiler so the scanner never ends a
        // block simply because it contains an ordinary MTSPR LR/CTR/GQR.
        public static bool IsNativeSprWrite(int spr) =>
            spr != Gekko.DEC && spr != Gekko.SDR1 &&
            spr is not (284 or 285 or 923 or 268 or 269 or 287) &&
            (spr < 528 || spr > 543);

        // PowerPC has no delay slots. Native branch edges are selected by the
        // CFG builder, while hardware controls terminate the current path.
        public static bool IsTerminalForCFG(in Assembly.ICacheEntry op, uint pc)
        {
            if (op.Index is Assembly.OpIndexes.ASM_BC or Assembly.OpIndexes.ASM_ISYNC or
                Assembly.OpIndexes.ASM_TW or Assembly.OpIndexes.ASM_TWI or
                Assembly.OpIndexes.ASM_ICBI or Assembly.OpIndexes.ASM_DCBZ) return false;
            if (op.Index == Assembly.OpIndexes.ASM_MTSPR && IsNativeSprWrite(op.SPR)) return false;
            if (op.Index == Assembly.OpIndexes.ASM_B &&
                DirectTarget(pc, in op) == unchecked(pc + 4)) return false;
            return IsTerminal(op.Index);
        }

        // A branch target is calculated in guest byte addresses, then mapped to
        // the executable backing at the destination. Gekko has no delay slot.
        public static uint DirectTarget(uint pc, in Assembly.ICacheEntry op)
        {
            if (op.Index == Assembly.OpIndexes.ASM_B)
            {
                uint delta = unchecked((uint)((int)(op.BranchOffset << 6) >> 6));
                return unchecked((op.AA == 0 ? pc : 0u) + delta);
            }
            if (op.Index == Assembly.OpIndexes.ASM_BC)
                return unchecked((op.AA == 0 ? pc : 0u) + (uint)(op.Displacement & ~3));
            return 0;
        }

        // The CTR test must be performed after any requested decrement. The CR
        // bit is numbered from the MSB (BI 0 = CR bit 31), not from the LSB.
        public static bool TestCondition(byte bo, byte bi, uint cr, uint ctr)
        {
            bool counter = (bo & 4) != 0 || ((ctr != 0) ^ ((bo & 2) != 0));
            bool condition = (bo & 16) != 0 || (((cr >> (31 - bi)) & 1) == ((bo >> 3) & 1));
            return counter && condition;
        }
    }
}
