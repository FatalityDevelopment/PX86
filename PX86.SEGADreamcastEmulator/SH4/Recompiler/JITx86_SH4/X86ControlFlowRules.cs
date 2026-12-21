#nullable disable
using ISA = PX86.SH4;
using static global::PX86.SEGADreamcastEmulator.SH4.SH4;

namespace PX86.SEGADreamcastEmulator.SH4
{
    public static unsafe partial class JITx86
    {
        private static bool IsConditionalBranch(ref ISA.ICacheEntry op) =>
            (OpcodeFlags[op.Index] & OpConditionalBranch) != 0;

        private static bool HasDelaySlot(ref ISA.ICacheEntry op) =>
            (OpcodeFlags[op.Index] & OpDelaySlotOwner) != 0;

        private static bool IsControlFlow(ref ISA.ICacheEntry op) =>
            (OpcodeFlags[op.Index] & (OpConditionalBranch | OpDelaySlotOwner)) != 0;

        private static bool IsRegisterJump(ref ISA.ICacheEntry op) =>
            (OpcodeFlags[op.Index] & OpRegisterJump) != 0;

        // Branches taken when T is set (BT, BT.S).
        private static bool BranchesOnTrue(ref ISA.ICacheEntry op) =>
            op.Index == ISA.OpIndexes.ASM_BT || op.Index == ISA.OpIndexes.ASM_BT_S;

        // A compiled head another block already runs: a forward edge leaves to it rather than
        // copying its code into this block.
        private static bool IsExistingCompiledBlockHeadTarget(int target, int currentStart) =>
            (uint)target < (uint)_icacheEntries && target != currentStart && IsLiveHead(target);

        // The literal-pool word MOV.W/MOV.L @(disp,PC) reads, as its byte offset in the region.
        private static bool TryGetLiteralOffset(ref ISA.ICacheEntry op, int index, out int offset, out int bytes)
        {
            if (op.Index == ISA.OpIndexes.ASM_MOV_L && op.Form == 8)
            {
                bytes = 4;
                offset = ((index * 2 + 4) & ~3) + (int)op.Reg0 * 4;
                return true;
            }
            bytes = 2;
            offset = index * 2 + 4 + (int)op.Reg0 * 2;
            return op.Index == ISA.OpIndexes.ASM_MOV_W && op.Form == 8;
        }

        // The same for a literal the block may read in place. In a mapped page, one in the next
        // page is a load like any other.
        private static bool TryGetPageLiteral(ref ISA.ICacheEntry op, int index, out int offset, out int bytes) =>
            TryGetLiteralOffset(ref op, index, out offset, out bytes) && !OutsidePage(offset >> 1);

        private static bool IsOtherPageLiteral(int index) =>
            _paged && TryGetLiteralOffset(ref _icache[index], index, out int offset, out _) && OutsidePage(offset >> 1);

        // A literal compiled in as a constant: the block owns it, and no write has touched it
        // since a block last did.
        private static bool IsConstantLiteral(int offset, int bytes) =>
            !_icache[offset >> 1].literalRewritten && !_icache[offset + bytes - 1 >> 1].literalRewritten;

        private static uint ReadLiteral(int offset, int bytes) => bytes == 4
            ? *(uint*)((byte*)_execRAM + offset)
            : (uint)*(short*)((byte*)_execRAM + offset);

        // ---- Register use --------------------------------------------------------------------
        // Guest GPRs (bits 0-15) an instruction reads and may write; UseT for SR.T.
        internal const uint UseT = 1u << 16;
        // Writes or reads something a register mask does not describe (memory writes, MAC, FPU
        // and control registers): never part of a polling loop.
        internal const uint UseOther = 1u << 17;
        // A write to SR may exchange R0-R7 with the other bank.
        private const uint SwapsBank = 0xFFu | UseT | UseOther;

        internal static void GetRegisterUse(ref ISA.ICacheEntry op, out uint reads, out uint writes)
        {
            uint r0 = 1u << (int)(op.Reg0 & 15), r1 = 1u << (int)(op.Reg1 & 15);
            reads = writes = 0;
            switch (op.Index)
            {
                case ISA.OpIndexes.ASM_NOP: case ISA.OpIndexes.ASM_OCBI: case ISA.OpIndexes.ASM_OCBP: case ISA.OpIndexes.ASM_OCBWB:
                    return;
                case ISA.OpIndexes.ASM_ADD:
                    reads = op.Form == 0 ? r0 | r1 : r1; writes = r1; return;
                case ISA.OpIndexes.ASM_SUB: case ISA.OpIndexes.ASM_XTRCT: case ISA.OpIndexes.ASM_SHAD: case ISA.OpIndexes.ASM_SHLD:
                    reads = r0 | r1; writes = r1; return;
                case ISA.OpIndexes.ASM_AND: case ISA.OpIndexes.ASM_OR: case ISA.OpIndexes.ASM_XOR:
                    if (op.Form == 0) { reads = r0 | r1; writes = r1; }
                    else reads = writes = 1u;
                    return;
                case ISA.OpIndexes.ASM_ADDC: case ISA.OpIndexes.ASM_SUBC:
                    reads = r0 | r1 | UseT; writes = r1 | UseT; return;
                case ISA.OpIndexes.ASM_DIV1:
                    reads = r0 | r1 | UseT | UseOther; writes = r1 | UseT | UseOther; return;
                case ISA.OpIndexes.ASM_ADDV: case ISA.OpIndexes.ASM_SUBV:
                    reads = r0 | r1; writes = r1 | UseT; return;
                case ISA.OpIndexes.ASM_NEGC:
                    reads = r0 | UseT; writes = r1 | UseT; return;
                case ISA.OpIndexes.ASM_MOV:
                    reads = op.Form == 0 ? r0 : 0u; writes = r1; return;
                case ISA.OpIndexes.ASM_NEG: case ISA.OpIndexes.ASM_NOT: case ISA.OpIndexes.ASM_SWAP_B: case ISA.OpIndexes.ASM_SWAP_W:
                case ISA.OpIndexes.ASM_EXTS_B: case ISA.OpIndexes.ASM_EXTS_W: case ISA.OpIndexes.ASM_EXTU_B: case ISA.OpIndexes.ASM_EXTU_W:
                    reads = r0; writes = r1; return;
                case ISA.OpIndexes.ASM_CMP_EQ: case ISA.OpIndexes.ASM_TST:
                    reads = op.Form == 0 ? r0 | r1 : 1u; writes = UseT; return;
                case ISA.OpIndexes.ASM_CMP_GE: case ISA.OpIndexes.ASM_CMP_GT: case ISA.OpIndexes.ASM_CMP_HI:
                case ISA.OpIndexes.ASM_CMP_HS: case ISA.OpIndexes.ASM_CMP_STR:
                    reads = r0 | r1; writes = UseT; return;
                case ISA.OpIndexes.ASM_CMP_PL: case ISA.OpIndexes.ASM_CMP_PZ:
                    reads = r0; writes = UseT; return;
                case ISA.OpIndexes.ASM_SETT: case ISA.OpIndexes.ASM_CLRT:
                    writes = UseT; return;
                case ISA.OpIndexes.ASM_MOVT:
                    reads = UseT; writes = r0; return;
                case ISA.OpIndexes.ASM_DT: case ISA.OpIndexes.ASM_ROTL: case ISA.OpIndexes.ASM_ROTR:
                case ISA.OpIndexes.ASM_SHAL: case ISA.OpIndexes.ASM_SHAR: case ISA.OpIndexes.ASM_SHLL: case ISA.OpIndexes.ASM_SHLR:
                    reads = r0; writes = r0 | UseT; return;
                case ISA.OpIndexes.ASM_ROTCL: case ISA.OpIndexes.ASM_ROTCR:
                    reads = r0 | UseT; writes = r0 | UseT; return;
                case ISA.OpIndexes.ASM_SHLL2: case ISA.OpIndexes.ASM_SHLL8: case ISA.OpIndexes.ASM_SHLL16:
                case ISA.OpIndexes.ASM_SHLR2: case ISA.OpIndexes.ASM_SHLR8: case ISA.OpIndexes.ASM_SHLR16:
                    reads = writes = r0; return;
                case ISA.OpIndexes.ASM_MOVA:
                    writes = 1u; return;
                case ISA.OpIndexes.ASM_PREF:
                    reads = r0; writes = UseOther; return;
                case ISA.OpIndexes.ASM_MUL_L: case ISA.OpIndexes.ASM_MULS_W: case ISA.OpIndexes.ASM_MULU_W:
                case ISA.OpIndexes.ASM_DMULS_L: case ISA.OpIndexes.ASM_DMULU_L:
                    reads = r0 | r1; writes = UseOther; return;
                case ISA.OpIndexes.ASM_DIV0S:
                    reads = r0 | r1; writes = UseOther | UseT; return;
                case ISA.OpIndexes.ASM_DIV0U:
                    writes = UseOther | UseT; return;
                case ISA.OpIndexes.ASM_FCMP_EQ: case ISA.OpIndexes.ASM_FCMP_GT:
                    reads = UseOther; writes = UseT; return;
                case ISA.OpIndexes.ASM_BT: case ISA.OpIndexes.ASM_BF: case ISA.OpIndexes.ASM_BT_S: case ISA.OpIndexes.ASM_BF_S:
                    reads = UseT; return;
                case ISA.OpIndexes.ASM_JMP: case ISA.OpIndexes.ASM_JSR: case ISA.OpIndexes.ASM_BRAF: case ISA.OpIndexes.ASM_BSRF:
                case ISA.OpIndexes.ASM_LDS:
                    reads = r0; writes = UseOther; return;
                case ISA.OpIndexes.ASM_LDC:
                    reads = r0; writes = op.Form == 0 ? SwapsBank : UseOther; return;
                case ISA.OpIndexes.ASM_LDC_L when op.Form == 0:
                    reads = r0; writes = SwapsBank | r0; return;
                case ISA.OpIndexes.ASM_LDS_L when op.Form == 4:
                    reads = r0; writes = UseOther | r0; return;
                case ISA.OpIndexes.ASM_AND_B: case ISA.OpIndexes.ASM_OR_B: case ISA.OpIndexes.ASM_XOR_B:
                    reads = 1u | UseOther; writes = UseOther; return;
                case ISA.OpIndexes.ASM_TST_B:
                    reads = 1u | UseOther; writes = UseT; return;
                case ISA.OpIndexes.ASM_TAS_B:
                    reads = r0; writes = UseOther | UseT; return;
                case ISA.OpIndexes.ASM_MAC_L: case ISA.OpIndexes.ASM_MAC_W:
                    reads = r0 | r1 | UseOther; writes = r0 | r1 | UseOther; return;
                case ISA.OpIndexes.ASM_STS:
                    reads = UseOther; writes = r0; return;
                case ISA.OpIndexes.ASM_STC:
                    reads = UseOther | UseT; writes = op.Form == 7 ? r1 : r0; return;
            }
            // Literal loads, then the memory accesses from their one description. Everything
            // else (the FPU set, control flow) touches no GPR.
            if (TryGetLiteralOffset(ref op, 0, out _, out _))
            {
                writes = r1;
                return;
            }
            if (!Instructions.SH4.DecodeMemory(ref op, 0, out Instructions.MemoryAccess m))
            {
                reads = writes = UseOther;
                return;
            }
            reads = m.Base < 16 ? 1u << m.Base : UseOther;
            if (m.Index >= 0) reads |= 1u << m.Index;
            uint data = m.Data < 16 ? 1u << m.Data : UseOther;
            if (m.Store) { reads |= data; writes = UseOther; }
            else writes = data;
            if (m.Adjust != 0) writes |= 1u << m.Base;
        }

        // Register-only instructions: they cannot leave the block or fault (CanRetainDecoded
        // checked their mode) and never see the clock, so their retirement is batched and one
        // may run ahead of the branch whose slot it fills.
        private static bool IsCountBatchable(ref ISA.ICacheEntry op) =>
            !IsControlFlow(ref op) &&
            op.Index is not (ISA.OpIndexes.ASM_PREF or ISA.OpIndexes.ASM_LDTLB or ISA.OpIndexes.ASM_SLEEP or ISA.OpIndexes.ASM_TRAPA or
                ISA.OpIndexes.ASM_AND_B or ISA.OpIndexes.ASM_OR_B or ISA.OpIndexes.ASM_XOR_B or ISA.OpIndexes.ASM_TST_B or
                ISA.OpIndexes.ASM_TAS_B or ISA.OpIndexes.ASM_MAC_L or ISA.OpIndexes.ASM_MAC_W or ISA.OpIndexes.ASM_LDC_L or ISA.OpIndexes.ASM_LDS_L) &&
            !(op.Index == ISA.OpIndexes.ASM_LDC && op.Form == 0) && !(op.Index == ISA.OpIndexes.ASM_LDS && op.Form == 4) &&
            (TryGetLiteralOffset(ref op, 0, out _, out _) || !Instructions.SH4.DecodeMemory(ref op, 0, out _));
    }
}
