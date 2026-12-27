using PX86;
namespace PX86.PS2Emulator.EE
{
    public static unsafe partial class JITx86
    {
    public enum X86CompileMode
    {
        Standalone,
        Chain
    }

    public sealed class X64RegPlan
    {
        // Split EE state bases.  The dispatcher/init block establishes these once;
        // instruction skeletons only consume the plan and emit instruction behavior.
        public X64Reg GPrBase;
        public X64Reg HIloSABase;
        public X64Reg HIloSA1Base;
        public X64Reg CPrBase;
        public X64Reg FPrBase;
        public X64Reg FCrBase;
        public X64Reg FAccBase;

        // Block frame base. Locals are addressed off this register, never off RSP, so a
        // native CALL into an inlined-JAL footer does not shift local displacements and
        // the footer needs no return-address bookkeeping of its own.
        public X64Reg FrameBase;

        // Scratch registers for skeletons.
        public X64Reg T0;
        public X64Reg T1;
        public X64Reg T2;
        public X64Reg Count;

        public bool CheckOverflow = true;
        public X86CompileMode CompileMode;
        public long ChainLink0Ptr;
        public long ChainLink1Ptr;
        public long ChainLink2Ptr;
        public long ChainLink3Ptr;
        // Static CFG exits already know the authoritative destination ICacheEntry*.
        // These gates consume R10 = that exact entry pointer and therefore skip the
        // GlobalIndex * sizeof(ICacheEntry) address calculation without duplicating
        // any cache-valid/delegate state.
        public long ChainKnownLink0Ptr;
        public long ChainKnownLink1Ptr;
        public long ChainKnownLink2Ptr;

        // Per-block base-use analysis. Defaults stay conservative for external callers
        // that build with a manually supplied plan. X86BlockBuilder overwrites these
        // before EmitInitBlock so short blocks do not load unused state bases from
        // EEJitContext. Push/pop preservation is unchanged; this only removes dead
        // context pointer loads.
        public bool UseGPrBase = true;
        public bool UseHIloSABase = true;
        public bool UseHIloSA1Base = true;
        public bool UseCPrBase = true;
        public bool UseFPrBase = true;
        public bool UseFCrBase = true;
        public bool UseFAccBase = true;
        public bool UseVu0Base = true;
        public bool UseVu0NonvolatileXmm;
        // Legacy compile-time switches retained for builder compatibility. VU0 state is
        // always authoritative at RBP + static offset; no GPR flag-state cache is emitted.
        public bool UseVu0FlagStateCache;
        public bool Vu0FlagStateCacheRunMode;
        public bool Vu0FlagStateCacheActive;
        // Compile-time only: current macro destination store is provably dead because
        // the next linear macro fully overwrites the same lanes before any read/exit.
        public bool SuppressVu0DestWrite;
        // Compile-time: VU0 is provably idle at this point of the block -- a Finish gate ran
        // earlier in an unbroken run of COP2 macro ops. Cleared by any other instruction,
        // VCALLMS/VCALLMSR and every in-block entry label. Trusted only straight from the
        // macro at Vu0KnownIdleProducer: a delay-slot copy, a tail clone or the code after
        // an inlined call is not reached from whatever the emitter compiled just before it.
        public bool Vu0KnownIdle;
        public int Vu0KnownIdleProducer = -1;
        // Compile-time: by VF register (32 = ACC), the lanes (bit 0 = x) whose stored bits are
        // already clamped, and of those the ones with a clear sign bit, as left by the macro at
        // Vu0ClampProducer. Reading a clamped lane needs no operand clamp (the clamp is
        // idempotent). Trusted only when that producer is the instruction immediately before
        // on an unbroken path with no VU0 gate in between; otherwise TryEmit discards it.
        // VF00 is always both.
        public readonly byte[] Vu0ClampedLanes = NewVu0Lanes(), Vu0PositiveLanes = NewVu0Lanes();
        private static byte[] NewVu0Lanes()
        {
            byte[] lanes = new byte[33];
            lanes[0] = 0xF;
            return lanes;
        }
        internal void ForgetVu0Lanes()
        {
            System.Array.Clear(Vu0ClampedLanes, 1, 32);
            System.Array.Clear(Vu0PositiveLanes, 1, 32);
        }
        internal void ForgetVu0Lanes(uint vfMask)
        {
            for (vfMask &= ~1u; vfMask != 0; vfMask &= vfMask - 1)
            {
                int vf = System.Numerics.BitOperations.TrailingZeroCount(vfMask);
                Vu0ClampedLanes[vf] = 0;
                Vu0PositiveLanes[vf] = 0;
            }
        }
        public int Vu0ClampProducer;
        // Compile-time: the smartV2 notes macros leave for VU0 (VF bits ORed into
        // SmartVfMaybeRaw, ParkRow cleared) already made by the macros of an unbroken run
        // ending at Vu0SmartNoteProducer with no VU0 gate or start in between: VU0 has not
        // run since, so they still stand and a later macro of the run need not repeat them.
        public uint Vu0SmartNotedVf;
        public bool Vu0SmartParkCleared;
        public int Vu0SmartNoteProducer = -1;
        // Compile-time, chain blocks: XMM9 / XMM11 / XMM8 hold the clamped bits of the VF registers
        // in Vu0ClampSlotVf (-1 none), copied there by a macro that clamped them for an
        // operand. Valid through an unbroken run ending at Vu0ClampSlotProducer -- macros and
        // VU0-neutral ops, no VU0 gate or start in between, each VF a macro writes dropped
        // (XMM8's by any instruction but a macro) -- so a later operand read of the same VF
        // needs no load. Vu0ClampSlotWant:
        // the VF registers macros ahead read (set by the builder; only those take a slot).
        public readonly int[] Vu0ClampSlotVf = { -1, -1, -1 };
        // The lanes of each copy that are clamped; the others hold the register's stored bits.
        public readonly byte[] Vu0ClampSlotLanes = new byte[3];
        public int Vu0ClampSlotProducer = -1;
        public uint Vu0ClampSlotWant;
        // For each VF in Vu0ClampSlotWant: how many instructions ahead its next read is.
        public readonly int[] Vu0VfNextRead = new int[32];
        // Compile-time: XMM0 holds lanes of Vu0Xmm0Reg (a VF, or 32 for ACC) as the macro at
        // Vu0Xmm0Producer left them: clamped in Vu0Xmm0Lanes, and Vu0Xmm0Whole when it is the
        // stored register bit for bit. Valid only for the macro right after it with no gate in
        // between; TryEmit hands it to that macro as Vu0Xmm0In*.
        public int Vu0Xmm0Reg = -1;
        public int Vu0Xmm0Lanes;
        public bool Vu0Xmm0Whole;
        public int Vu0Xmm0Producer = -1;
        public int Vu0Xmm0In = -1;
        public int Vu0Xmm0InLanes;
        public bool Vu0Xmm0InWhole;
        // Compile-time, chain blocks: the lanes (bit 0 = x) whose sticky conditions a run of
        // flag-dead macros has collected in XMM5/XMM7 and not yet added to STATUS (0 none), and
        // whether they may stay there past the current macro: the builder emits another macro
        // that leaves both alone right after it (MacroArithmetic.KeepsSticky).
        public int Vu0StickyLanes;
        public bool Vu0StickyMayCarry;
        // Every lane of this macro's ACC write is itself overwritten before anything reads it
        // from memory: only the next macro reads it, and takes it from XMM0. It is not stored.
        public bool Vu0AccStoreDead;
        // Write-through guest GPR cache (JITx86.GprCache): the guest GPR each cache host
        // register holds (-1 none), the instruction that left the mapping, the next victim,
        // and the guests written through the cache by the instruction being emitted.
        public readonly int[] GprCacheGuest = { -1, -1 };
        public int GprCacheProducer = -1;
        // The cache as a conditional branch's not-taken side leaves it to the instruction at
        // GprCarryIndex (-1 none).
        public int GprCarryIndex = -1, GprCarry0, GprCarry1;
        // Proven low address bits per guest GPR (AddressAlignment): four bits each, which of
        // them are known and their value, and the copy a control instruction's delay slot uses.
        public System.UInt128 AlignKnown;
        public System.UInt128 AlignValue;
        public int AlignProducer = -1;
        public System.UInt128 AlignSnapshotKnown;
        public System.UInt128 AlignSnapshotValue;
        public int AlignSnapshotIndex = -1;
        // Memory runs (MemoryRuns): the pointers standing (bit = base, + 32 for stores) as of
        // AlignProducer, what each covers, and the run being emitted.
        public ulong LivePointers;
        public ulong AlignSnapshotPointers;
        public readonly int[] PointerLow = new int[64], PointerHigh = new int[64], PointerMask = new int[64], PointerValue = new int[64];
        internal MemoryRuns.Run MemoryRun;
        // Where the direct load/store body finds its host address: the page's backing and the
        // offset added to it.
        public X64Reg MemoryHostBase = X64Reg.R11;
        public X64Reg MemoryHostOffset = X64Reg.RCX;
        public int GprCacheVictim;
        public uint GprCacheWrittenMask;
        // Guests the next straight-line instructions may read; a write outside it is not
        // worth a host register. All ones unless the builder narrowed it for this op.
        public uint GprCacheWantMask = 0xFFFFFFFFu;
        // Subset read soon after the current instruction. Compile-time allocation hint,
        // never architectural state; an absent hint must not invalidate a cached value.
        public uint GprCacheNearMask = 0xFFFFFFFFu;
        // Compile-time COP1 value provenance. A set bit means the FPR holds the
        // already-normalized result of a proved producer, not raw MTC1/LWC1 bits.
        // The bank remains authoritative; only redundant operand normalization is
        // omitted. Knowledge is discarded at non-linear entries like the GPR cache.
        public uint FpuNormalizedMask;
        // O and U of the COP1 instruction being emitted are cleared by a later one before anything
        // can read them.
        public bool FpuFlagsDead;
        public bool FAccNormalized;
        public int FpuNormalizedProducer = -1;
        // Chain-only normalized COP1 operand cache in XMM7/XMM8. The FPR bank
        // remains authoritative for MFC1/raw moves, exits and helper calls.
        // These are compilation facts, never guest architectural state.
        public readonly int[] FpuOperandCacheGuest = { -1, -1 };
        public int FpuOperandCacheProducer = -1;
        public int FpuOperandCacheVictim;
        public uint FpuOperandCacheWantMask;
        public uint FpuOperandCacheRepeatMask;
        public uint FpuOperandCurrentWriteMask;
        public bool FpuOperandNoReadAllocate;
        // COUNT cycles retired by earlier instructions but not yet added to COUNT when the
        // current instruction is emitted (memory ops only; 0 for everything else). A
        // memory op's rare paths add exactly this before anything that observes COUNT.
        public int PendingCountCycles;
        // Compile-time only: the architectural MAC mirror is overwritten by the next
        // arithmetic macro before any observer. Flag-pipe publication still occurs.
        public bool SuppressVu0MacMirrorWrite;
        // This flag-writing macro's MAC and its Z/S conditions in STATUS are dead: another flag
        // writer follows in straight-line code before anything that can read them. Only its
        // sticky STATUS bits are kept.
        public bool Vu0FlagsDead;
        // Memory emission: the access being emitted is a merge store (SWL/SWR/SDL/SDR),
        // whose shifts take R10; and R10 still holds this store's MapEntry at its
        // invalidation test (a single-use store that skipped seeding its ICache slot).
        public bool PendingMergeStore;
        public bool StoreMapEntryInR10;
        public bool UseTlbMapBase;
        // True when the block contains any non-SP TLB memory operation. When VU0 owns
        // RBP the pointer is kept in the local frame instead of RBP.
        public bool UseTlbMapPointer;
        // SP (r29) has no dedicated path. It resolves through the TLB like every other
        // memory base and reuses its resolved MapEntry* slot via MemoryResolveCacheMask.

        // Compile-time embedded host pointers for this block. Generated code loads
        // these as immediates instead of reading block-local stack slots on every exit.
        public long RuntimeStatePtr;
        public long CurrentCacheBasePtr;
        public long CurrentCacheEntryPtr;
        // Compile-time only: exact guest instruction currently being emitted.
        // A bounded VU0 interlock yield returns to this same instruction on the
        // next scheduler tick without retiring it.
        public int CurrentInstructionIndex;
        // While a branch's delay slot is being emitted: the branch's index, else -1. A
        // VU0 macro gate that has to yield in the slot resumes at the branch, which then
        // decides again -- resuming at the slot itself would lose the decision and fall
        // through to the instruction after it.
        public int DelaySlotBranchIndex = -1;
        // Compile-time default already published by the generated prologue. Exit
        // fragments may omit an identical nextPCindex store without changing state.
        public int DefaultNextPcIndex;


        // Per-block resolved MapEntry reuse. A bit means the block contains repeated
        // memory accesses through that GPR base, so the prologue allocates a zero-initialized
        // cached MapEntry* slot for it. Architectural replacement of the base clears the
        // slot; self ADDI/ADDIU/DADDI/DADDIU pointer walks preserve the resolved lineage.
        // This is compile-time metadata only; it adds no managed calls to generated code.
        public uint MemoryResolveCacheMask;
        // Compile-time only. A selected base may feed a cached-RAM store in this block;
        // read-only lineages do not need to resolve and save the ICache backing.
        public uint MemoryStoreBaseMask;
        // Streaming-linear bodies have one entry and no internal control-flow joins.
        // Their first access to a lineage can resolve and seed inline without testing
        // a frame-local sentinel that is guaranteed to be empty on block entry.
        public bool MemoryReuseStraightLine;
        // Compile-time diagnostic state only. A bit means an earlier emitted memory
        // instruction has seeded this selected base since its last architectural write.
        // It never participates in runtime correctness; runtime slots are explicitly
        // cleared when the guest base register is modified.
        public uint MemoryBaseReuseCompileSeenMask;

        // Strong straight-line resolved-map reuse. A bit means repeated memory accesses
        // through that GPR base may directly reuse the MapEntry* seeded by an earlier
        // access on the same emitted path. The compile-time seed mask is cleared whenever
        // an instruction materially replaces that GPR value. Self ADDI/ADDIU/DADDI/DADDIU
        // pointer walks preserve the lineage and therefore preserve the seed.
        //
        // SP (r29) keeps the stronger stack-only rule in EE.cs: once seeded, later SP
        // accesses also omit RAM-type/HW dispatch and SP stores omit code-cache invalidation.
        public uint DirectMemoryReuseMask;
        public uint DirectMemorySeedMask;

        // Straight-line compile-time GPR constant propagation. Enabled only for
        // streaming-linear blocks with one runtime entry. Known address bases let memory
        // emitters resolve RAM/scratch/HW routing at JIT compile time and emit only the
        // required native path.
        public bool EnableKnownGprConstants;
        public uint KnownGprMask;
        public readonly ulong[] KnownGprValues = new ulong[32];
        public readonly int[] MemoryBaseUses = new int[32];

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        // Whether NoteMemoryBaseCompileAccess(reg) would report an earlier access (no change).
        public bool MemoryBaseCompileSeen(int reg) =>
            reg != 0 && (MemoryBaseReuseCompileSeenMask & (1u << (reg & 31))) != 0;

        public bool NoteMemoryBaseCompileAccess(int reg)
        {
            if (reg == 0)
                return false;
            uint bit = 1u << (reg & 31);
            if ((MemoryResolveCacheMask & bit) == 0)
                return false;
            bool reuse = (MemoryBaseReuseCompileSeenMask & bit) != 0;
            MemoryBaseReuseCompileSeenMask |= bit;
            return reuse;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void KillMemoryBaseCompileReuse(uint writeMask)
        {
            MemoryBaseReuseCompileSeenMask &= ~writeMask;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public bool TryGetKnownGprValue(int reg, out ulong value)
        {
            if (reg == 0)
            {
                value = 0;
                return true;
            }
            uint bit = 1u << (reg & 31);
            if (EnableKnownGprConstants && (KnownGprMask & bit) != 0)
            {
                value = KnownGprValues[reg & 31];
                return true;
            }
            value = 0;
            return false;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void SetKnownGprValue(int reg, ulong value)
        {
            if (reg == 0)
                return;
            reg &= 31;
            KnownGprValues[reg] = value;
            KnownGprMask |= 1u << reg;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void KillKnownGprValue(int reg)
        {
            if (reg != 0)
                KnownGprMask &= ~(1u << (reg & 31));
        }


        public const int Register128Shift = 4;   // sizeof(Register128) = 16
        public const int Register128Bytes = 1 << Register128Shift;
        public const int RegisterFloatShift = 2; // sizeof(RegisterFloat) = 4
        public const int RegisterFloatBytes = 1 << RegisterFloatShift;
        public const int CPrShift = 2;            // sizeof(uint) = 4
        public const int CPrBytes = 1 << CPrShift;

        // Unified RAM.CPU_REGISTERS_EE chain layout.
        public const int GprBankOffset = 0;
        public const int HiLoSaBankOffset = 33 * Register128Bytes;
        public const int HiLoSa1BankOffset = HiLoSaBankOffset + 3 * Register128Bytes;
        public const int CprBankOffset = HiLoSa1BankOffset + 3 * Register128Bytes;
        public const int FprBankOffset = CprBankOffset + 32 * CPrBytes;
        public const int FcrBankOffset = FprBankOffset + 32 * RegisterFloatBytes;
        public const int FAccBankOffset = FcrBankOffset + 32 * RegisterFloatBytes;

        // Every architectural bank is a view onto the one pinned RAM.CPU_REGISTERS_EE
        // allocation (see EE.InitRegisters), so both compile modes address all of them
        // through a single base register plus a bank displacement. Standalone blocks used
        // to burn seven nonvolatile registers on separate bank pointers; collapsing them
        // frees R12-R15/RSI/RDI and lets the block keep a real frame base register.
        public int ResolveHiLoSaOffset(int relative) => HiLoSaBankOffset + relative;
        public int ResolveHiLoSa1Offset(int relative) => HiLoSa1BankOffset + relative;
        public int CprOffsetFromBase(int relative) => CprBankOffset + relative;
        public int FprOffsetFromBase(int relative) => FprBankOffset + relative;
        public int FcrOffsetFromBase(int relative) => FcrBankOffset + relative;
        public int FAccOffsetFromBase(int relative) => FAccBankOffset + relative;

        // True when the block touches any architectural bank and therefore needs the
        // unified state base materialized and preserved.
        public bool UseUnifiedStateBase =>
            UseGPrBase || UseHIloSABase || UseHIloSA1Base ||
            UseCPrBase || UseFPrBase || UseFCrBase || UseFAccBase;

        // Centralized pointer math.  Register128 scalar integer lane is u64_1/u32_1
        // at FieldOffset(0); RegisterFloat is overlapped at FieldOffset(0).
        // Instruction emitters must use these instead of open-coded shifts/constants.
        public const int GprScalarOffset = 0;
        public const int FprScalarOffset = 0;
        public const int FcrScalarOffset = 0;
        public const int FAccScalarOffset = 0;

        public static int GprOffset(int reg) => reg * Register128Bytes + GprScalarOffset;
        public static int HiLoSaOffset(int slot) => slot * Register128Bytes + GprScalarOffset;
        public static int CprOffset(int reg) => reg * CPrBytes;
        public static int FprOffset(int reg) => reg * RegisterFloatBytes + FprScalarOffset;
        public static int FcrOffset(int reg) => reg * RegisterFloatBytes + FcrScalarOffset;
        public static int FAccOffset() => FAccScalarOffset;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void ResetDefaults()
        {
            Vu0KnownIdle = false;
            Vu0KnownIdleProducer = -1;
            ForgetVu0Lanes();
            Vu0ClampProducer = -1;
            Vu0SmartNoteProducer = -1;
            Vu0ClampSlotVf[0] = -1;
            Vu0ClampSlotVf[1] = -1;
            Vu0ClampSlotVf[2] = -1;
            Vu0ClampSlotProducer = -1;
            Vu0ClampSlotWant = 0;
            Vu0Xmm0Reg = -1;
            Vu0Xmm0Producer = -1;
            Vu0Xmm0In = -1;
            Vu0StickyLanes = 0;
            Vu0StickyMayCarry = false;
            Vu0AccStoreDead = false;
            GprCacheGuest[0] = -1;
            GprCacheGuest[1] = -1;
            GprCacheProducer = -1;
            GprCarryIndex = -1;
            AlignProducer = -1;
            AlignSnapshotIndex = -1;
            LivePointers = 0;
            MemoryRun = null;
            MemoryHostBase = X64Reg.R11;
            MemoryHostOffset = X64Reg.RCX;
            GprCacheVictim = 0;
            GprCacheWrittenMask = 0;
            GprCacheWantMask = 0xFFFFFFFFu;
            GprCacheNearMask = 0xFFFFFFFFu;
            FpuNormalizedMask = 0;
            FpuFlagsDead = false;
            FAccNormalized = false;
            FpuNormalizedProducer = -1;
            FpuOperandCacheGuest[0] = -1;
            FpuOperandCacheGuest[1] = -1;
            FpuOperandCacheProducer = -1;
            FpuOperandCacheVictim = 0;
            FpuOperandCacheWantMask = 0;
            FpuOperandCacheRepeatMask = 0;
            FpuOperandCurrentWriteMask = 0;
            FpuOperandNoReadAllocate = false;
            // One unified state base for every architectural bank.
            GPrBase = X64Reg.RBX;
            HIloSABase = X64Reg.RBX;
            HIloSA1Base = X64Reg.RBX;
            CPrBase = X64Reg.RBX;
            FPrBase = X64Reg.RBX;
            FCrBase = X64Reg.RBX;
            FAccBase = X64Reg.RBX;
            FrameBase = X64Reg.R14;

            T0 = X64Reg.RAX;
            T1 = X64Reg.RCX;
            T2 = X64Reg.RDX;
            Count = X64Reg.RCX;

            CheckOverflow = true;
            CompileMode = X86CompileMode.Standalone;
            ChainLink0Ptr = 0;
            ChainLink1Ptr = 0;
            ChainLink2Ptr = 0;
            ChainLink3Ptr = 0;
            ChainKnownLink0Ptr = 0;
            ChainKnownLink1Ptr = 0;
            ChainKnownLink2Ptr = 0;
            UseGPrBase = true;
            UseHIloSABase = true;
            UseHIloSA1Base = true;
            UseCPrBase = true;
            UseFPrBase = true;
            UseFCrBase = true;
            UseFAccBase = true;
            UseVu0Base = true;
            UseVu0NonvolatileXmm = true;
            UseVu0FlagStateCache = false;
            Vu0FlagStateCacheRunMode = false;
            Vu0FlagStateCacheActive = false;
            SuppressVu0DestWrite = false;
            SuppressVu0MacMirrorWrite = false;
            Vu0FlagsDead = false;
            UseTlbMapBase = false;
            UseTlbMapPointer = false;
            RuntimeStatePtr = 0;
            CurrentCacheBasePtr = 0;
            CurrentCacheEntryPtr = 0;
            CurrentInstructionIndex = -1;
            DelaySlotBranchIndex = -1;
            DefaultNextPcIndex = int.MinValue;
            MemoryResolveCacheMask = 0;
            MemoryStoreBaseMask = 0;
            MemoryReuseStraightLine = false;
            MemoryBaseReuseCompileSeenMask = 0;
            DirectMemoryReuseMask = 0;
            DirectMemorySeedMask = 0;
            EnableKnownGprConstants = false;
            KnownGprMask = 0;
        }


        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void ResetChainDefaults()
        {
            ResetDefaults();
            CompileMode = X86CompileMode.Chain;
            UseGPrBase = true;
            UseHIloSABase = false;
            UseHIloSA1Base = false;
            UseCPrBase = false;
            UseFPrBase = false;
            UseFCrBase = false;
            UseFAccBase = false;
            UseVu0Base = true;
            UseVu0NonvolatileXmm = true;
            UseVu0FlagStateCache = false;
            Vu0FlagStateCacheRunMode = false;
            Vu0FlagStateCacheActive = false;
            UseTlbMapBase = false;
            UseTlbMapPointer = true;
        }


        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static X64RegPlan Default()
        {
            X64RegPlan plan = new X64RegPlan();
            plan.ResetDefaults();
            return plan;
        }
    }
}
}
