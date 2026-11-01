using PX86;

using ICacheEntry = global::PX86.VR4300.ICacheEntry;
namespace PX86.N64Emulator
{
    // Inside the namespace: PX86.OpIndexes (the VU macro set) would win otherwise.
    using OpIndexes = global::PX86.VR4300.OpIndexes;

    public static unsafe partial class JITx86_VR4300
    {
        // cacheValid is the freshness authority. canJIT is native eligibility only.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool CanJitDecoded(X86InstructionSet instructionSet, ref ICacheEntry op)
        {
            // An undecodable word is retained so native emission raises its failure.
            if (op.Width != 4) return true;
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
                case OpIndexes.ASM_BEQ: case OpIndexes.ASM_BNE: case OpIndexes.ASM_BLEZ: case OpIndexes.ASM_BGTZ:
                case OpIndexes.ASM_BEQL: case OpIndexes.ASM_BNEL: case OpIndexes.ASM_BLEZL: case OpIndexes.ASM_BGTZL:
                case OpIndexes.ASM_BGEZ: case OpIndexes.ASM_BGEZAL: case OpIndexes.ASM_BLTZ: case OpIndexes.ASM_BLTZAL:
                case OpIndexes.ASM_BGEZL: case OpIndexes.ASM_BGEZALL: case OpIndexes.ASM_BLTZL: case OpIndexes.ASM_BLTZALL:
                case OpIndexes.ASM_BC1F: case OpIndexes.ASM_BC1T: case OpIndexes.ASM_BC1FL: case OpIndexes.ASM_BC1TL:
                case OpIndexes.ASM_J: case OpIndexes.ASM_JAL: case OpIndexes.ASM_JR: case OpIndexes.ASM_JALR:
                case OpIndexes.ASM_BREAK: case OpIndexes.ASM_SYSCALL: case OpIndexes.ASM_ERET:
                    return true;
                default:
                    return false;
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
            // Invalid nested control flow is retained and emitted as a native failure exit.
            return CanJitDecoded(instructionSet, ref delay);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsStaticAbsoluteJump(int index)
        {
            return index == OpIndexes.ASM_J || index == OpIndexes.ASM_JAL;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsRegisterJump(ref ICacheEntry op)
        {
            // Decode is authoritative.
            return op.Width == 4 && (op.Index == OpIndexes.ASM_JR || op.Index == OpIndexes.ASM_JALR);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsConditionalBranch(ref ICacheEntry op)
        {
            if (op.Width != 4) return false;
            switch (op.Index)
            {
                case OpIndexes.ASM_BEQ: case OpIndexes.ASM_BNE: case OpIndexes.ASM_BLEZ: case OpIndexes.ASM_BGTZ:
                case OpIndexes.ASM_BEQL: case OpIndexes.ASM_BNEL: case OpIndexes.ASM_BLEZL: case OpIndexes.ASM_BGTZL:
                case OpIndexes.ASM_BGEZ: case OpIndexes.ASM_BGEZAL: case OpIndexes.ASM_BLTZ: case OpIndexes.ASM_BLTZAL:
                case OpIndexes.ASM_BGEZL: case OpIndexes.ASM_BGEZALL: case OpIndexes.ASM_BLTZL: case OpIndexes.ASM_BLTZALL:
                case OpIndexes.ASM_BC1F: case OpIndexes.ASM_BC1T: case OpIndexes.ASM_BC1FL: case OpIndexes.ASM_BC1TL:
                    return true;
                default:
                    return false;
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsLikelyBranch(ref ICacheEntry op)
        {
            switch (op.Index)
            {
                case OpIndexes.ASM_BEQL: case OpIndexes.ASM_BNEL: case OpIndexes.ASM_BLEZL: case OpIndexes.ASM_BGTZL:
                case OpIndexes.ASM_BGEZL: case OpIndexes.ASM_BGEZALL: case OpIndexes.ASM_BLTZL: case OpIndexes.ASM_BLTZALL:
                case OpIndexes.ASM_BC1FL: case OpIndexes.ASM_BC1TL:
                    return true;
                default:
                    return false;
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsLinkBranch(ref ICacheEntry op)
        {
            return op.Index == OpIndexes.ASM_BGEZAL || op.Index == OpIndexes.ASM_BLTZAL ||
                   op.Index == OpIndexes.ASM_BGEZALL || op.Index == OpIndexes.ASM_BLTZALL;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool CanJit(int index)
        {
            return index >= 0 && !IsBannedJitInstruction(index);
        }

        // Window index of a conditional branch target: the instruction after the delay
        // slot plus the offset.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static int GetBranchTargetIndexForBlock(ref ICacheEntry op, int branchIndex)
        {
            return branchIndex + 1 + op.Imm;
        }

        // Window index of a J/JAL target: the 256 MiB segment of the delay slot and the
        // 26-bit field. Outside the window when the target is not under this mapping.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static int GetJumpTargetIndexForBlock(ICacheView cache, ref ICacheEntry op, int jumpIndex)
        {
            ulong target = ((cache.Address(jumpIndex) + 4) & ~0x0fffffffUL) | ((ulong)op.Target << 2);
            long index = cache.IndexOf(target >> 2);
            return index >= int.MinValue && index <= int.MaxValue ? (int)index : int.MinValue;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void MarkBounce(ICacheView cache, int index)
        {
            MarkNotCompiled(cache, index);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void MarkBounceWithDelaySlot(ICacheView cache, int index)
        {
            MarkBounce(cache, index);
            if ((uint)(index + 1) >= (uint)cache.Length)
                return;

            if ((uint)index < (uint)cache.Length && IsControlFlowWithDelaySlot(ref cache[index]))
            {
                EnsureDecoded(cache, index + 1);
                MarkBounce(cache, index + 1);
            }
        }
    }
}
