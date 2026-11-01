using PX86;

namespace PX86.N64Emulator
{
    using OpIndexes = global::PX86.RSP.OpIndexes;
    using ICacheEntry = global::PX86.RSP.ICacheEntry;

    public static unsafe partial class JITx86_RSP
    {
        // cacheValid is the freshness authority. canJIT is native eligibility only.
        private static bool CanJitDecoded(X86InstructionSet instructionSet, ref ICacheEntry op)
        {
            // An undecodable word is retained so native emission raises its failure.
            if (op.Width != 4) return true;
            return IsBuilderOwnedInstruction(op.Index) ||
                   (instructionSet != null && instructionSet.HasEmitter(op.Index));
        }

        private static bool IsBuilderOwnedInstruction(int index)
        {
            switch (index)
            {
                case OpIndexes.ASM_BEQ: case OpIndexes.ASM_BNE: case OpIndexes.ASM_BLEZ: case OpIndexes.ASM_BGTZ:
                case OpIndexes.ASM_BGEZ: case OpIndexes.ASM_BGEZAL: case OpIndexes.ASM_BLTZ: case OpIndexes.ASM_BLTZAL:
                case OpIndexes.ASM_J: case OpIndexes.ASM_JAL: case OpIndexes.ASM_JR: case OpIndexes.ASM_JALR:
                    return true;
                default:
                    return false;
            }
        }

        private static bool IsBannedJitInstruction(int index) => false;

        private static bool IsLegalJitDelaySlot(X86InstructionSet instructionSet, ref ICacheEntry delay) =>
            CanJitDecoded(instructionSet, ref delay);

        private static bool IsStaticAbsoluteJump(int index) => index == OpIndexes.ASM_J || index == OpIndexes.ASM_JAL;

        private static bool IsRegisterJump(ref ICacheEntry op) =>
            op.Width == 4 && (op.Index == OpIndexes.ASM_JR || op.Index == OpIndexes.ASM_JALR);

        private static bool IsConditionalBranch(ref ICacheEntry op)
        {
            if (op.Width != 4) return false;
            switch (op.Index)
            {
                case OpIndexes.ASM_BEQ: case OpIndexes.ASM_BNE: case OpIndexes.ASM_BLEZ: case OpIndexes.ASM_BGTZ:
                case OpIndexes.ASM_BGEZ: case OpIndexes.ASM_BGEZAL: case OpIndexes.ASM_BLTZ: case OpIndexes.ASM_BLTZAL:
                    return true;
                default:
                    return false;
            }
        }

        // The RSP has no branch-likely.
        private static bool IsLikelyBranch(ref ICacheEntry op) => false;

        private static bool IsLinkBranch(ref ICacheEntry op) =>
            op.Index == OpIndexes.ASM_BGEZAL || op.Index == OpIndexes.ASM_BLTZAL;

        private static bool CanJit(int index) => index >= 0;

        // IMEM addresses wrap at 4 KiB: (PC + 4 + 4 * offset) & 0xffc.
        private static int GetBranchTargetIndexForBlock(ref ICacheEntry op, int branchIndex) =>
            (branchIndex + 1 + op.Imm) & 1023;

        private static int GetJumpTargetIndexForBlock(ICacheView cache, ref ICacheEntry op, int jumpIndex) =>
            (int)(op.Target & 1023);

        private static void MarkBounce(ICacheView cache, int index) => MarkNotCompiled(cache, index);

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
