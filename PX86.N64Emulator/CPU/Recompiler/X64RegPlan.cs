namespace PX86.N64Emulator
{
    public static unsafe partial class JITx86_VR4300
    {
        public sealed class X64RegPlan
        {
            public X64Reg GPrBase;
            public X64Reg HIloBase;
            public X64Reg CPrBase;
            public X64Reg IsBranchingBase;
            // Transient JR/JALR target. The resolver emits no calls while this is live.
            public X64Reg JumpTarget;

            public X64Reg T0;
            public X64Reg T1;
            public X64Reg T2;
            public X64Reg Count;
            public X64Reg TlbMapBase;

            public bool CheckOverflow = true;
            public bool EmittingDelaySlot;
            // The window index of the instruction being emitted (the IOP's op.iIndex; the
            // VR4300 entry has no index field). Set by the builder before every emit.
            public int CurrentIndex;
            // The window being compiled: virtual index of window index 0 (exits publish
            // BaseIndex + index to runState->GlobalIndex).
            public ulong BaseIndex;
            public long ChainLinkPtr;
            public long NormalChainLinkPtr;
            public long StaticBranchChainLinkPtr;
            public uint MemoryResolveCacheMask;
            public uint MemoryBaseCompileSeenMask;
            // Compiler-only: an architectural GPR whose write-through value is still
            // present in T0 (RAX). Never defer the architectural backing write.
            // Reset at control-flow joins and for any emitter that may clobber T0.
            public int HotAluGpr;
            public bool AllowHotAluReuse;
            public bool DeferDirectLoadCount;
            // RSP compiler only. A control-flow merge invalidates the known issue stages.
            public bool StageTracking;
            internal RSP.Pipeline Stages;
            internal int KnownStages;
            internal int PairEnd = -1;
            public void ForgetStage()
            {
                KnownStages = 0;
                PairEnd = -1;
                Stages = new RSP.Pipeline { S0 = uint.MaxValue, S1 = uint.MaxValue,
                    V0 = uint.MaxValue, V1 = uint.MaxValue, V2 = uint.MaxValue };
            }
            public readonly int[] MemoryBaseUses = new int[32];

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public bool NoteMemoryBaseCompileAccess(int reg)
            {
                reg &= 31;
                if (reg == 0) return false;
                uint bit = 1u << reg;
                bool seen = (MemoryBaseCompileSeenMask & bit) != 0;
                MemoryBaseCompileSeenMask |= bit;
                return seen;
            }

            public void KillMemoryBaseCompileReuse(uint mask) => MemoryBaseCompileSeenMask &= ~mask;

            public long ICacheBasePtr;
            public int ICacheCount;

            // 5a.2: compile-time constant GPR tracking.  Emission follows the
            // block's single in-block runtime path (branch taken edges are
            // terminal), so a bit set in ConstGprMask means ConstGprVal[n] is
            // GPr[n]'s exact runtime value at this emission point.  Loads and
            // stores with a constant base resolve their region at compile time
            // and emit with zero runtime resolution.
            public readonly ulong[] ConstGprVal = new ulong[32];
            public uint ConstGprMask;

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public bool TryGetConstGpr(int reg, out ulong value)
            {
                reg &= 31;
                if (reg == 0)
                {
                    value = 0;
                    return true;
                }
                if ((ConstGprMask & (1u << reg)) != 0)
                {
                    value = ConstGprVal[reg];
                    return true;
                }
                value = 0;
                return false;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public void SetConstGpr(int reg, ulong value)
            {
                reg &= 31;
                if (reg == 0)
                    return;
                ConstGprVal[reg] = value;
                ConstGprMask |= 1u << reg;
            }

            public void ClearConstGpr(int reg) => ConstGprMask &= ~(1u << (reg & 31));
            public void ClearAllConstGpr() => ConstGprMask = 0;

            // VR4300 GPRs, HI/LO and COP0 registers are 64-bit (CPU.Register / ulong).
            public const int RegisterShift = 3;
            public const int RegisterBytes = 1 << RegisterShift;
            public const int CPrShift = 3;
            public const int CPrBytes = 1 << CPrShift;

            public static int GprOffset(int reg) => reg * RegisterBytes;
            public static int HiLoOffset(int slot) => slot * RegisterBytes;
            public static int CprOffset(int reg) => reg * CPrBytes;

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public static X64RegPlan Default()
            {
                return new X64RegPlan
                {
                    GPrBase = X64Reg.RBX,
                    HIloBase = X64Reg.R12,
                    CPrBase = X64Reg.R13,
                    IsBranchingBase = X64Reg.R14,
                    JumpTarget = X64Reg.R8,

                    T0 = X64Reg.RAX,
                    T1 = X64Reg.RCX,
                    T2 = X64Reg.RDX,
                    Count = X64Reg.RCX,
                    TlbMapBase = X64Reg.RBP,

                    CheckOverflow = true,
                    ChainLinkPtr = 0,
                    NormalChainLinkPtr = 0,
                    StaticBranchChainLinkPtr = 0
                };
            }


            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public static X64RegPlan Chain(long chainLinkPtr, long normalChainLinkPtr, long staticBranchChainLinkPtr)
            {
                X64RegPlan p = Default();
                p.ChainLinkPtr = chainLinkPtr;
                p.NormalChainLinkPtr = normalChainLinkPtr;
                p.StaticBranchChainLinkPtr = staticBranchChainLinkPtr;
                // Permanent native-chain COUNT.  The dispatcher owns R15 for the
                // duration of RunX86Chain and compiled blocks retire directly into
                // R15D instead of performing a CP0-memory RMW per instruction.
                p.Count = X64Reg.R15;
                return p;
            }
        }
    }
}
