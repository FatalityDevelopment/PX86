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
        private static bool IsUpBranchInstruction(R5900.ICacheEntry[] cache, int target)
        {
            if (cache == null || (uint)target >= (uint)cache.Length)
                return false;
            ref R5900.ICacheEntry landing = ref cache[target];
            return landing.cacheValid && IsConditionalBranch(ref landing) && landing.bTarget <= target;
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
        private static bool IsExistingCompiledBlockHeadTarget(R5900.ICacheEntry[] cache, int target, int currentStart)
        {
            if (cache == null || (uint)target >= (uint)cache.Length || target == currentStart)
                return false;

            if (_xcache == null || (uint)target >= (uint)_xcache.Length)
                return false;

            return cache[target].cacheValid &&
                   cache[target].isBlockHead &&
                   cache[target].isBlockJit;
        }
    }
}
