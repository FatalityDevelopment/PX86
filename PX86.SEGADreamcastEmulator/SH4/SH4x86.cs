using PX86.SEGADreamcastEmulator.Memory;
using PX86.SEGADreamcastEmulator.HWController;

namespace PX86.SEGADreamcastEmulator.SH4
{
    public unsafe partial class SH4
    {
        // Instructions a block may hold.
        public void Setx86Limit(int limit) => JITx86.DefaultLinearScanLimit = limit;

        // The emitted run loop: compiled blocks chained to each other for at least 'cycles'
        // clocks (a block runs to its end), with interrupts, exceptions, standby, region changes
        // and the code only the interpreter runs. Returns the clocks run or a negative error.
        public delegate* unmanaged<long, int> RunX86Chain;

        // Pinned store-queue words (Ccn.storeQueues), written by emitted code.
        public uint[] StoreQueues = GC.AllocateArray<uint>(16, pinned: true);

        // Derive everything emitted code keys on from the architectural state. Emitted writes to
        // SR and FPSCR keep the same fields current themselves.
        internal void SyncX86State()
        {
            RuntimeState* rs = runState;
            uint sr = GPr[SR].u32, fpscr = GPr[FPSCR].u32;
            rs->pendingInterrupt = (sr & SR_BL) == 0 && rs->PendingLevel > (int)((sr >> 4) & 15u);
            rs->Mode = rs->BaseAddress | (fpscr & FPSCR_SZ) >> 20 | (fpscr & FPSCR_PR) >> 18 |
                (sr & SR_FD) >> 13 | (~sr & SR_MD) >> 27 | (Paged ? JITx86.ModePaged : 0u);
            rs->JumpLimit = Paged || rs->GlobalMaxIndex < 0 ? 0u : (uint)rs->GlobalMaxIndex + 1;
            // Exceptions masked; round to zero for RM = 1, denormals as zero both ways for DN = 1.
            rs->Mxcsr = 0x1F80u | ((fpscr & FPSCR_RM) == 1 ? 0x6000u : 0u) | ((fpscr & FPSCR_DN) != 0 ? 0x8040u : 0u);
            rs->ICachePtr = (IntPtr)ICachePtrs[rs->Region == 0 ? TLB.REGION_BIOS : rs->Region];
            rs->PrivilegedTablePtr = (IntPtr)(tlb.Translating ? JITx86.TranslatedTables : JITx86.FastLoadTable);
            rs->UserTablePtr = (IntPtr)(tlb.Translating ? JITx86.UserTables : JITx86.FastLoadTable);
            rs->TablePtr = (sr & SR_MD) != 0 ? rs->PrivilegedTablePtr : rs->UserTablePtr;
            rs->ChainStop = InterpreterOnly;
        }

        // The code being run is in a page the MMU maps.
        private bool Paged => tlb.Translating && runState->BaseAddress - 0x80000000u >= 0x40000000u;

        // Pages of 1 KB, and what user mode may not fetch, are left to the interpreter.
        internal bool InterpreterOnly => userBreaksArmed || tlb.Watching ||
            runState->pendingInterrupt && runState->PendingCode == Ubc.UserBreakCode ||
            tlb.Translating && (Paged ? runState->GlobalMaxIndex - runState->GlobalMinIndex != 0x7FF : (GPr[SR].u32 & SR_MD) == 0);
    }
}
