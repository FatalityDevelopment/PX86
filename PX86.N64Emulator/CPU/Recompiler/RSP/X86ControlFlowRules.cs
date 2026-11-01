using PX86;

namespace PX86.N64Emulator
{
    using OpIndexes = global::PX86.RSP.OpIndexes;
    using ICacheEntry = global::PX86.RSP.ICacheEntry;

    public static unsafe partial class JITx86_RSP
    {
        private static bool IsAlwaysTakenConditionalBranch(ref ICacheEntry op)
        {
            switch (op.Index)
            {
                case OpIndexes.ASM_BEQ:
                    return op.Rs == op.Rt;
                case OpIndexes.ASM_BGEZ:
                case OpIndexes.ASM_BGEZAL:
                case OpIndexes.ASM_BLEZ:
                    return (op.Rs & 31) == 0;
                default:
                    return false;
            }
        }

        private static bool IsImmediateJumpBlockHead(ref ICacheEntry op) => op.Width == 4 && op.Index == OpIndexes.ASM_J;

        private static bool IsDirectJal(ref ICacheEntry op) => op.Width == 4 && op.Index == OpIndexes.ASM_JAL;

        private static bool IsControlFlowWithDelaySlot(ref ICacheEntry op) =>
            op.Width == 4 && (op.Index == OpIndexes.ASM_J || op.Index == OpIndexes.ASM_JAL ||
                              op.Index == OpIndexes.ASM_JR || op.Index == OpIndexes.ASM_JALR ||
                              IsConditionalBranch(ref op));

        // BREAK ends its path: it halts the RSP.
        private static bool IsTerminalSystemControl(int index) => index == OpIndexes.ASM_BREAK;

        private static bool IsExistingCompiledBlockHeadTarget(ICacheView cache, int target, int currentStart)
        {
            if (cache == null || (uint)target >= (uint)cache.Length || target == currentStart)
                return false;
            return cache[target].cacheValid && cache[target].isBlockHead && cache[target].isBlockJit;
        }
    }
}
