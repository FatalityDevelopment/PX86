using PX86;

using ICacheEntry = global::PX86.VR4300.ICacheEntry;
namespace PX86.N64Emulator
{
    // Inside the namespace: PX86.OpIndexes (the VU macro set) would win otherwise.
    using OpIndexes = global::PX86.VR4300.OpIndexes;

    public static unsafe partial class JITx86_VR4300
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsAlwaysTakenConditionalBranch(ref ICacheEntry op)
        {
            switch (op.Index)
            {
                case OpIndexes.ASM_BEQ:
                case OpIndexes.ASM_BEQL:
                    return op.Rs == op.Rt;

                case OpIndexes.ASM_BGEZ:
                case OpIndexes.ASM_BGEZAL:
                case OpIndexes.ASM_BGEZL:
                case OpIndexes.ASM_BGEZALL:
                    return (op.Rs & 31) == 0;

                case OpIndexes.ASM_BLEZ:
                case OpIndexes.ASM_BLEZL:
                    return (op.Rs & 31) == 0;

                default:
                    return false;
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsImmediateJumpBlockHead(ref ICacheEntry op)
        {
            return op.Width == 4 && op.Index == OpIndexes.ASM_J;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsDirectJal(ref ICacheEntry op)
        {
            return op.Width == 4 && op.Index == OpIndexes.ASM_JAL;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsControlFlowWithDelaySlot(ref ICacheEntry op)
        {
            return op.Width == 4 && (op.Index == OpIndexes.ASM_J ||
                   op.Index == OpIndexes.ASM_JAL ||
                   op.Index == OpIndexes.ASM_JR ||
                   op.Index == OpIndexes.ASM_JALR ||
                   IsConditionalBranch(ref op));
        }

        // BREAK, SYSCALL and ERET end their path: the first two raise their exception,
        // ERET returns from one.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsTerminalSystemControl(int index)
        {
            return index == OpIndexes.ASM_BREAK ||
                   index == OpIndexes.ASM_SYSCALL ||
                   index == OpIndexes.ASM_ERET;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsExistingCompiledBlockHeadTarget(ICacheView cache, int target, int currentStart)
        {
            if (cache == null || (uint)target >= (uint)cache.Length || target == currentStart)
                return false;

            return cache[target].cacheValid &&
                   cache[target].isBlockHead &&
                   cache[target].isBlockJit;
        }
    }
}
