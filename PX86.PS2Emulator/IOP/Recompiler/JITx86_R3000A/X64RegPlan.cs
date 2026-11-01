namespace PX86.PS2Emulator.IOP.Recompiler
{
    public static unsafe partial class JITx86_R3000A
    {
        public enum X86CompileMode
        {
            Standalone,
            Chain
        }

        public sealed class X64RegPlan
        {
            public X64Reg GPrBase;
            public X64Reg HIloSABase;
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
            public X86CompileMode CompileMode = X86CompileMode.Standalone;
            public long ChainLinkPtr;
            public long NormalChainLinkPtr;
            public long StaticBranchChainLinkPtr;
            public bool UseTlbMapBase;
            public uint MemoryResolveCacheMask;
            public uint MemoryBaseCompileSeenMask;
            // Compiler-only: an architectural GPR whose write-through value is still
            // present in T0 (RAX). Never defer the architectural backing write.
            // Reset at control-flow joins and for any emitter that may clobber T0.
            public int HotAluGpr;
            public bool AllowHotAluReuse;
            // Only used by the direct-RAM-load guard grouping in the block builder.
            // Ordinary accesses must always test CP0 Status bit 16 individually.
            public bool OmitIsolatedModeGuard;
            public bool DeferDirectLoadCount;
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
            public readonly uint[] ConstGprVal = new uint[32];
            public uint ConstGprMask;

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public bool TryGetConstGpr(int reg, out uint value)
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
            public void SetConstGpr(int reg, uint value)
            {
                reg &= 31;
                if (reg == 0)
                    return;
                ConstGprVal[reg] = value;
                ConstGprMask |= 1u << reg;
            }

            public void ClearConstGpr(int reg) => ConstGprMask &= ~(1u << (reg & 31));
            public void ClearAllConstGpr() => ConstGprMask = 0;

            public const int Register32Shift = 2;
            public const int Register32Bytes = 1 << Register32Shift;
            public const int CPrShift = 2;
            public const int CPrBytes = 1 << CPrShift;

            public const int GprScalarOffset = 0;

            public static int GprOffset(int reg) => reg * Register32Bytes + GprScalarOffset;
            public static int HiLoSaOffset(int slot) => slot * Register32Bytes + GprScalarOffset;
            public static int CprOffset(int reg) => reg * CPrBytes;

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public static X64RegPlan Default()
            {
                return new X64RegPlan
                {
                    GPrBase = X64Reg.RBX,
                    HIloSABase = X64Reg.R12,
                    CPrBase = X64Reg.R13,
                    IsBranchingBase = X64Reg.R14,
                    JumpTarget = X64Reg.R8,

                    T0 = X64Reg.RAX,
                    T1 = X64Reg.RCX,
                    T2 = X64Reg.RDX,
                    Count = X64Reg.RCX,
                    TlbMapBase = X64Reg.RBP,

                    CheckOverflow = true,
                    CompileMode = X86CompileMode.Standalone,
                    ChainLinkPtr = 0,
                    NormalChainLinkPtr = 0,
                    StaticBranchChainLinkPtr = 0
                };
            }


            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public static X64RegPlan Chain(long chainLinkPtr, long normalChainLinkPtr, long staticBranchChainLinkPtr)
            {
                X64RegPlan p = Default();
                p.CompileMode = X86CompileMode.Chain;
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
