#nullable disable
namespace PX86.SEGADreamcastEmulator.SH4
{
    public static unsafe partial class JITx86
    {
        // Where execution goes after a delay slot that has to leave the block.
        internal const byte ContinueNext = 0;       // the instruction after the op
        internal const byte ContinueIndex = 1;      // a known index
        internal const byte ContinueRegister = 2;   // RuntimeState.GlobalNewAddress

        public sealed class X64RegPlan
        {
            // Permanent chain registers, established once by RunX86Chain and nonvolatile across
            // every emitted block and call. RBX holds the one register bank (RAM.CPU_REGISTERS_SH4),
            // RSI RuntimeState, R13 the load table, R14 the frame, R15 the cycle count and RBP
            // SR.T as 0 or 1 (the bank's copy is brought current where anything can see it).
            public const X64Reg Bank = X64Reg.RBX;
            public const X64Reg RunState = X64Reg.RSI;
            public const X64Reg TFlag = X64Reg.RBP;

            public long ChainLink0Ptr, ChainLink1Ptr, ChainLink2Ptr, ChainLink3Ptr;
            public long ChainKnownLink0Ptr, ChainKnownLink1Ptr, ChainKnownLink2Ptr;

            // Compile-time embedded host pointer of the region's cache.
            public long CurrentCacheBasePtr;
            // RuntimeState.Mode the block is compiled for, and the mode bits of the current
            // instruction (FSCHG flips SZ inside a block).
            public uint BlockMode;
            public uint CurrentMode;
            // Compile-time only: guest instruction being emitted, its routine (0 = main body).
            public int CurrentInstructionIndex;
            public int CurrentBody;
            // While a delay slot is being emitted: its branch's index (else -1) and where the
            // path goes after the slot.
            public int DelaySlotBranchIndex = -1;
            public byte Continuation;
            public int ContinuationIndex;
            // Cycles retired by earlier instructions but not yet added to the count when the
            // current instruction is emitted. A rare path adds exactly this first.
            public int PendingCountCycles;

            // The host flags still encode T as this condition code (0x4 = E ...) while nothing
            // was emitted since FlagsPosition: the branch after a compare needs no test.
            public int FlagsCc = -1;
            public int FlagsPosition = -1;

            // Write-through guest GPR cache (JITx86.GprCache): the guest GPR each cache host
            // register holds (-1 none), the instruction that left the mapping, the next victim,
            // and the guests written through the cache by the instruction being emitted.
            public readonly int[] GprCacheGuest = { -1, -1 };
            public int GprCacheProducer = -1;
            public int GprCacheVictim;
            public uint GprCacheWrittenMask;
            // Guests the next straight-line instructions may read; a write outside it is not
            // worth a host register.
            public uint GprCacheWantMask;
            // Subset read soon after the current instruction: an allocation hint.
            public uint GprCacheNearMask;

            // Runs of accesses through one base (X86BlockBuilder.SelectMemoryBaseReuse): the last
            // instruction a base stays resolved for, and what it has moved by since.
            public readonly int[] ResolvedUntil = new int[16];
            public readonly int[] ResolvedOffset = new int[16];
            // Base whose resolved host address is in R11 (-1 none).
            public int HostBase = -1;

            // Another path joins, or control leaves: nothing stays resolved.
            public void ForgetResolvedBases()
            {
                System.Array.Fill(ResolvedUntil, -1);
                HostBase = -1;
            }

            public static int RegOffset(int bankRegister) => bankRegister * 4;

            public void ResetChainDefaults()
            {
                ChainLink0Ptr = _chainLink0Ptr;
                ChainLink1Ptr = _chainLink1Ptr;
                ChainLink2Ptr = _chainLink2Ptr;
                // Blocks of a fast boot look for the boot ROM's system calls; the boot drops them.
                ChainLink3Ptr = _sh4.runState->FastBoot ? _chainFastBootLink3Ptr : _chainLink3Ptr;
                ChainKnownLink0Ptr = _chainKnownLink0Ptr;
                ChainKnownLink1Ptr = _chainKnownLink1Ptr;
                ChainKnownLink2Ptr = _chainKnownLink2Ptr;
                CurrentCacheBasePtr = 0;
                BlockMode = CurrentMode = 0;
                CurrentInstructionIndex = -1;
                CurrentBody = 0;
                DelaySlotBranchIndex = -1;
                Continuation = ContinueNext;
                ContinuationIndex = -1;
                PendingCountCycles = 0;
                FlagsCc = FlagsPosition = -1;
                ForgetResolvedBases();
                GprCacheGuest[0] = GprCacheGuest[1] = -1;
                GprCacheProducer = -1;
                GprCacheVictim = 0;
                GprCacheWrittenMask = 0;
                GprCacheWantMask = GprCacheNearMask = 0;
            }
        }
    }
}
