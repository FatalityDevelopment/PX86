using OpIndexes = global::PX86.R3000A.OpIndexes;
using PX86;
using static global::PX86.PS2Emulator.IOP.IOP;

using ICacheEntry = global::PX86.R3000A.ICacheEntry;
namespace PX86.PS2Emulator.IOP.Recompiler
{
    public static unsafe partial class JITx86_R3000A
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsAlwaysTakenConditionalBranch(ref ICacheEntry op)
        {
            switch (op.Index)
            {
                case global::PX86.R3000A.OpIndexes.ASM_BEQ:
                    return op.Rs == op.Rt;

                case global::PX86.R3000A.OpIndexes.ASM_BGEZ:
                case global::PX86.R3000A.OpIndexes.ASM_BGEZAL:
                    return (op.Rs & 31) == 0;

                case global::PX86.R3000A.OpIndexes.ASM_BLEZ:
                    return (op.Rs & 31) == 0;

                default:
                    return false;
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsImmediateJumpBlockHead(ref ICacheEntry op)
        {
            return op.Index == global::PX86.R3000A.OpIndexes.ASM_J;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsDirectJal(ref ICacheEntry op)
        {
            return op.Index == global::PX86.R3000A.OpIndexes.ASM_JAL;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsControlFlowWithDelaySlot(ref ICacheEntry op)
        {
            return op.Index == global::PX86.R3000A.OpIndexes.ASM_J ||
                   op.Index == global::PX86.R3000A.OpIndexes.ASM_JAL ||
                   op.Index == global::PX86.R3000A.OpIndexes.ASM_JR ||
                   op.Index == global::PX86.R3000A.OpIndexes.ASM_JALR ||
                   IsConditionalBranch(ref op);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsTerminalSystemControl(int index)
        {
            return index == global::PX86.R3000A.OpIndexes.ASM_BREAK ||
                   index == global::PX86.R3000A.OpIndexes.ASM_SYSCALL || IsUnconditionalTrap(index);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool IsExistingCompiledBlockHeadTarget(ICacheEntry[] cache, int target, int currentStart)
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
