using PX86;

using static global::PX86.PS2Emulator.EE.EE;

namespace PX86.PS2Emulator.EE
{
    public static unsafe partial class JITx86
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsConditionalBranch(ref R5900.ICacheEntry op)
        {
            return IsDecodedConditionalBranch(ref op);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static bool IsAlwaysTakenConditionalBranch(ref R5900.ICacheEntry op)
        {
            if ((uint)op.Index >= (uint)AlwaysTakenBranchKinds.Length)
                return false;

            byte kind = AlwaysTakenBranchKinds[op.Index];
            return kind == AlwaysTakenSameRegisters
                ? op.Rs == op.Rt
                : kind == AlwaysTakenRsZero && (op.Rs & 31) == 0;
        }

        // Up-branch rule, landing side: an up-branch (conditional branch whose target is at
        // or above itself) may only be entered through the dispatcher -- it is inlined
        // solely when it IS the block head. A native forward edge that lands ON an
        // up-branch would re-enter its taken edge natively and close a loop that never
        // visits the dispatcher, so every forward edge checks the instruction it lands on.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsUpBranchInstruction(DecodedOps cache, int target)
        {
            if (cache == null || (uint)target >= (uint)cache.Count)
                return false;
            if (!cache.IsCached(target))
                return false;
            ref R5900.ICacheEntry landing = ref cache[target];
            return IsConditionalBranch(ref landing) && landing.bTarget <= target;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsImmediateJumpBlockHead(ref R5900.ICacheEntry op)
        {
            return op.Index == R5900.OpIndexes.ASM_J;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsDirectJal(ref R5900.ICacheEntry op)
        {
            return op.Index == R5900.OpIndexes.ASM_JAL;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsRegisterJump(ref R5900.ICacheEntry op)
        {
            return op.Index == R5900.OpIndexes.ASM_JR || op.Index == R5900.OpIndexes.ASM_JALR;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsControlFlowWithDelaySlot(ref R5900.ICacheEntry op)
        {
            return op.Index == R5900.OpIndexes.ASM_J ||
                   op.Index == R5900.OpIndexes.ASM_JAL ||
                   op.Index == R5900.OpIndexes.ASM_JR ||
                   op.Index == R5900.OpIndexes.ASM_JALR ||
                   IsConditionalBranch(ref op);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsTerminalSystemControl(int index)
        {
            return index == R5900.OpIndexes.ASM_BREAK ||
                   index == R5900.OpIndexes.ASM_SYSCALL ||
                   index == R5900.OpIndexes.ASM_ERET;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsExistingCompiledBlockHeadTarget(DecodedOps cache, int target, int currentStart)
        {
            if (cache == null || (uint)target >= (uint)cache.Count || target == currentStart)
                return false;

            ref JitICacheEntry head = ref cache.Jit[target];
            return head.cacheValid && head.isBlockHead && head.isBlockJit;
        }
    }
}
