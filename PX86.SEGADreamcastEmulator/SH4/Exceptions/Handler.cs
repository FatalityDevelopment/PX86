namespace PX86.SEGADreamcastEmulator.SH4
{
    public unsafe partial class SH4
    {
        // Exception codes raised by an opcode (address errors, FPU disable, illegal).
        // In a delay slot the return address is the branch, which re-executes.
        private void ProcessException(uint expevt)
        {
            RuntimeState* rs = runState;
            Register* r = GPr;
            bool slot = rs->InDelay != 0;
            if (slot)
            {
                if (expevt == EXPEVT_ILLEGAL) expevt = EXPEVT_SLOT_ILLEGAL;
                else if (expevt == EXPEVT_FPU_DISABLE) expevt = EXPEVT_SLOT_FPU_DISABLE;
            }
            // TRAPA returns past itself; every other exception re-executes.
            uint pc = slot ? rs->BranchPC : expevt == EXPEVT_TRAPA ? Position + 2 : Position;
            rs->ExceptionCount++;
            rs->LastExceptionCode = expevt;
            rs->LastExceptionPC = pc;
            tlb.hw.ccn.Expevt = expevt;
            r[SPC].u32 = pc;
            r[SSR].u32 = r[SR].u32;
            r[SGR].u32 = r[R15].u32;
            SetSR(r[SR].u32 | SR_MD | SR_RB | SR_BL);
            rs->isBranching = BranchNone;
            rs->InDelay = 0;
            // TLB misses vector to VBR + 0x400; a user break goes to DBR when BRCR.UBDE is set.
            Position = expevt == EXPEVT_USER_BREAK && tlb.hw.ubc.UserBreakToDBR ? r[DBR].u32
                : r[VBR].u32 + (expevt is >= EXPEVT_TLB_MISS_READ and <= EXPEVT_TLB_MISS_WRITE ? 0x400u : 0x100u);
        }
    }
}
