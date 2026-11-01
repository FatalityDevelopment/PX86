using OpIndexes = global::PX86.R3000A.OpIndexes;
using PX86;
using static global::PX86.PS2Emulator.IOP.IOP;

using ICacheEntry = global::PX86.R3000A.ICacheEntry;
namespace PX86.PS2Emulator.IOP.Recompiler
{
    public static unsafe partial class JITx86_R3000A
    {
        // cacheValid is the freshness authority. canJIT is native eligibility only.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool CanJitDecoded(X86InstructionSet instructionSet, ref ICacheEntry op, int cacheIndex, int cacheLength)
        {
            return CanJitDecoded(instructionSet, ref op);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool CanJitDecoded(X86InstructionSet instructionSet, ref ICacheEntry op)
        {
            if (op.Index < 0) return true;
            if (IsBannedJitInstruction(op.Index))
                return false;

            // Match the EE acceptance contract: decoded does not mean native-capable.
            // The active native table is the authority for ordinary instructions;
            // control/system instructions are emitted directly by X86BlockBuilder.
            return IsBuilderOwnedInstruction(op.Index) ||
                   (instructionSet != null && instructionSet.HasEmitter(op.Index));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsBuilderOwnedInstruction(int index)
        {
            switch (index)
            {
                case global::PX86.R3000A.OpIndexes.ASM_BEQ:
                case global::PX86.R3000A.OpIndexes.ASM_BNE:
                case global::PX86.R3000A.OpIndexes.ASM_BLEZ:
                case global::PX86.R3000A.OpIndexes.ASM_BGTZ:
                case global::PX86.R3000A.OpIndexes.ASM_BGEZ:
                case global::PX86.R3000A.OpIndexes.ASM_BGEZAL:
                case global::PX86.R3000A.OpIndexes.ASM_BLTZ:
                case global::PX86.R3000A.OpIndexes.ASM_BLTZAL:
                case global::PX86.R3000A.OpIndexes.ASM_J:
                case global::PX86.R3000A.OpIndexes.ASM_JAL:
                case global::PX86.R3000A.OpIndexes.ASM_JR:
                case global::PX86.R3000A.OpIndexes.ASM_JALR:
                case global::PX86.R3000A.OpIndexes.ASM_BREAK:
                case global::PX86.R3000A.OpIndexes.ASM_SYSCALL:
                case global::PX86.R3000A.OpIndexes.ASM_RFE:
                    return true;
                default:
                    return IsUnconditionalTrap(index);
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsBannedJitInstruction(int index)
        {
            switch (index)
            {
                default:
                    return false;
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsLegalJitDelaySlot(X86InstructionSet instructionSet, ref ICacheEntry delay)
        {
            // Invalid nested control flow is retained and emitted as a native RI exit.
            return CanJitDecoded(instructionSet, ref delay);
        }

        // Trap encodings raised unconditionally by AllInstructions.cs are path
        // terminals in the emitted stream.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsUnconditionalTrap(int index)
        {
            if (index < 0) return true;
            switch (index)
            {
                case global::PX86.R3000A.OpIndexes.ASM_TEQ:
                case global::PX86.R3000A.OpIndexes.ASM_TEQI:
                case global::PX86.R3000A.OpIndexes.ASM_TGE:
                case global::PX86.R3000A.OpIndexes.ASM_TGEI:
                case global::PX86.R3000A.OpIndexes.ASM_TGEIU:
                case global::PX86.R3000A.OpIndexes.ASM_TGEU:
                case global::PX86.R3000A.OpIndexes.ASM_TLT:
                case global::PX86.R3000A.OpIndexes.ASM_TLTI:
                case global::PX86.R3000A.OpIndexes.ASM_TLTIU:
                case global::PX86.R3000A.OpIndexes.ASM_TLTU:
                case global::PX86.R3000A.OpIndexes.ASM_TNE:
                case global::PX86.R3000A.OpIndexes.ASM_TNEI:
                    return true;
                default:
                    return false;
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsStaticAbsoluteJump(int index)
        {
            return index == global::PX86.R3000A.OpIndexes.ASM_J || index == global::PX86.R3000A.OpIndexes.ASM_JAL;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsRegisterJump(ref ICacheEntry op)
        {
            // Decode is authoritative. Do not reject a decoded JR/JALR because
            // the cached raw word is stale, rewritten, or unavailable.
            if (op.Index == global::PX86.R3000A.OpIndexes.ASM_JR || op.Index == global::PX86.R3000A.OpIndexes.ASM_JALR)
                return true;

            uint raw = op.u32;
            if ((raw >> 26) != 0x00u)
                return false;

            uint funct = raw & 0x3Fu;
            return funct == 0x08u || funct == 0x09u;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsConditionalBranch(ref ICacheEntry op)
        {
            if (op.Index < 0) return false;
            uint raw = op.u32;
            uint primary = raw >> 26;

            switch (primary)
            {
                case 0x01:
                {
                    uint rt = (raw >> 16) & 31u;
                    return rt == 0x00u || rt == 0x01u || rt == 0x02u || rt == 0x03u ||
                           rt == 0x10u || rt == 0x11u || rt == 0x12u || rt == 0x13u;
                }
                case 0x04:
                case 0x05:
                case 0x06:
                case 0x07:
                case 0x14:
                case 0x15:
                case 0x16:
                case 0x17:
                    return true;

                case 0x10:
                    return false;

                default:
                    switch (op.Index)
                    {
                        case global::PX86.R3000A.OpIndexes.ASM_BEQ:
                        case global::PX86.R3000A.OpIndexes.ASM_BNE:
                        case global::PX86.R3000A.OpIndexes.ASM_BLEZ:
                        case global::PX86.R3000A.OpIndexes.ASM_BGTZ:
                        case global::PX86.R3000A.OpIndexes.ASM_BGEZ:
                        case global::PX86.R3000A.OpIndexes.ASM_BGEZAL:
                        case global::PX86.R3000A.OpIndexes.ASM_BLTZ:
                        case global::PX86.R3000A.OpIndexes.ASM_BLTZAL:
                            return true;
                        default:
                            return false;
                    }
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool CanJit(int index)
        {
            return index >= 0 && !IsBannedJitInstruction(index);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static int GetBranchTargetIndexForBlock(ref ICacheEntry op, int branchIndex)
        {
            return op.bTarget;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void MarkBounce(ICacheEntry[] cache, XCacheEntry[] xcache, int index)
        {
            MarkNotCompiled(cache, xcache, index);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void MarkBounceWithDelaySlot(IOP iop, ICacheEntry[] cache, XCacheEntry[] xcache, int index)
        {
            MarkBounce(cache, xcache, index);
            if ((uint)(index + 1) >= (uint)cache.Length)
                return;

            if ((uint)index < (uint)cache.Length && IsControlFlowWithDelaySlot(ref cache[index]))
            {
                EnsureDecoded(iop, cache, xcache, index + 1);
                MarkBounce(cache, xcache, index + 1);
            }
        }
    }
}
