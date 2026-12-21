using ISA = PX86.SH2;

namespace PX86.SEGASaturnEmulator.SH2
{
    public unsafe partial class SH2
    {
        private readonly delegate* managed<SH2, ref ISA.ICacheEntry, int>[] ExecTable = new delegate* managed<SH2, ref ISA.ICacheEntry, int>[256];

        private void InitializeExecTable()
        {
            ExecTable[ISA.OpIndexes.ASM_ADD] = &_ASM_ADD;
            ExecTable[ISA.OpIndexes.ASM_ADDC] = &_ASM_ADDC;
            ExecTable[ISA.OpIndexes.ASM_ADDV] = &_ASM_ADDV;
            ExecTable[ISA.OpIndexes.ASM_AND] = &_ASM_AND;
            ExecTable[ISA.OpIndexes.ASM_AND_B] = &_ASM_AND_B;
            ExecTable[ISA.OpIndexes.ASM_BF] = &_ASM_BF;
            ExecTable[ISA.OpIndexes.ASM_BF_S] = &_ASM_BF_S;
            ExecTable[ISA.OpIndexes.ASM_BRA] = &_ASM_BRA;
            ExecTable[ISA.OpIndexes.ASM_BRAF] = &_ASM_BRAF;
            ExecTable[ISA.OpIndexes.ASM_BSR] = &_ASM_BSR;
            ExecTable[ISA.OpIndexes.ASM_BSRF] = &_ASM_BSRF;
            ExecTable[ISA.OpIndexes.ASM_BT] = &_ASM_BT;
            ExecTable[ISA.OpIndexes.ASM_BT_S] = &_ASM_BT_S;
            ExecTable[ISA.OpIndexes.ASM_CLRMAC] = &_ASM_CLRMAC;
            ExecTable[ISA.OpIndexes.ASM_CLRT] = &_ASM_CLRT;
            ExecTable[ISA.OpIndexes.ASM_CMP_EQ] = &_ASM_CMP_EQ;
            ExecTable[ISA.OpIndexes.ASM_CMP_GE] = &_ASM_CMP_GE;
            ExecTable[ISA.OpIndexes.ASM_CMP_GT] = &_ASM_CMP_GT;
            ExecTable[ISA.OpIndexes.ASM_CMP_HI] = &_ASM_CMP_HI;
            ExecTable[ISA.OpIndexes.ASM_CMP_HS] = &_ASM_CMP_HS;
            ExecTable[ISA.OpIndexes.ASM_CMP_PL] = &_ASM_CMP_PL;
            ExecTable[ISA.OpIndexes.ASM_CMP_PZ] = &_ASM_CMP_PZ;
            ExecTable[ISA.OpIndexes.ASM_CMP_STR] = &_ASM_CMP_STR;
            ExecTable[ISA.OpIndexes.ASM_DIV0S] = &_ASM_DIV0S;
            ExecTable[ISA.OpIndexes.ASM_DIV0U] = &_ASM_DIV0U;
            ExecTable[ISA.OpIndexes.ASM_DIV1] = &_ASM_DIV1;
            ExecTable[ISA.OpIndexes.ASM_DMULS_L] = &_ASM_DMULS_L;
            ExecTable[ISA.OpIndexes.ASM_DMULU_L] = &_ASM_DMULU_L;
            ExecTable[ISA.OpIndexes.ASM_DT] = &_ASM_DT;
            ExecTable[ISA.OpIndexes.ASM_EXTS_B] = &_ASM_EXTS_B;
            ExecTable[ISA.OpIndexes.ASM_EXTS_W] = &_ASM_EXTS_W;
            ExecTable[ISA.OpIndexes.ASM_EXTU_B] = &_ASM_EXTU_B;
            ExecTable[ISA.OpIndexes.ASM_EXTU_W] = &_ASM_EXTU_W;
            ExecTable[ISA.OpIndexes.ASM_JMP] = &_ASM_JMP;
            ExecTable[ISA.OpIndexes.ASM_JSR] = &_ASM_JSR;
            ExecTable[ISA.OpIndexes.ASM_LDC] = &_ASM_LDC;
            ExecTable[ISA.OpIndexes.ASM_LDC_L] = &_ASM_LDC_L;
            ExecTable[ISA.OpIndexes.ASM_LDS] = &_ASM_LDS;
            ExecTable[ISA.OpIndexes.ASM_LDS_L] = &_ASM_LDS_L;
            ExecTable[ISA.OpIndexes.ASM_MAC_L] = &_ASM_MAC_L;
            ExecTable[ISA.OpIndexes.ASM_MAC_W] = &_ASM_MAC_W;
            ExecTable[ISA.OpIndexes.ASM_MOV] = &_ASM_MOV;
            ExecTable[ISA.OpIndexes.ASM_MOV_B] = &_ASM_MOV_B;
            ExecTable[ISA.OpIndexes.ASM_MOV_L] = &_ASM_MOV_L;
            ExecTable[ISA.OpIndexes.ASM_MOV_W] = &_ASM_MOV_W;
            ExecTable[ISA.OpIndexes.ASM_MOVA] = &_ASM_MOVA;
            ExecTable[ISA.OpIndexes.ASM_MOVT] = &_ASM_MOVT;
            ExecTable[ISA.OpIndexes.ASM_MUL_L] = &_ASM_MUL_L;
            ExecTable[ISA.OpIndexes.ASM_MULS_W] = &_ASM_MULS_W;
            ExecTable[ISA.OpIndexes.ASM_MULU_W] = &_ASM_MULU_W;
            ExecTable[ISA.OpIndexes.ASM_NEG] = &_ASM_NEG;
            ExecTable[ISA.OpIndexes.ASM_NEGC] = &_ASM_NEGC;
            ExecTable[ISA.OpIndexes.ASM_NOP] = &_ASM_NOP;
            ExecTable[ISA.OpIndexes.ASM_NOT] = &_ASM_NOT;
            ExecTable[ISA.OpIndexes.ASM_OR] = &_ASM_OR;
            ExecTable[ISA.OpIndexes.ASM_OR_B] = &_ASM_OR_B;
            ExecTable[ISA.OpIndexes.ASM_ROTCL] = &_ASM_ROTCL;
            ExecTable[ISA.OpIndexes.ASM_ROTCR] = &_ASM_ROTCR;
            ExecTable[ISA.OpIndexes.ASM_ROTL] = &_ASM_ROTL;
            ExecTable[ISA.OpIndexes.ASM_ROTR] = &_ASM_ROTR;
            ExecTable[ISA.OpIndexes.ASM_RTE] = &_ASM_RTE;
            ExecTable[ISA.OpIndexes.ASM_RTS] = &_ASM_RTS;
            ExecTable[ISA.OpIndexes.ASM_SETT] = &_ASM_SETT;
            ExecTable[ISA.OpIndexes.ASM_SHAL] = &_ASM_SHAL;
            ExecTable[ISA.OpIndexes.ASM_SHAR] = &_ASM_SHAR;
            ExecTable[ISA.OpIndexes.ASM_SHLL] = &_ASM_SHLL;
            ExecTable[ISA.OpIndexes.ASM_SHLL16] = &_ASM_SHLL16;
            ExecTable[ISA.OpIndexes.ASM_SHLL2] = &_ASM_SHLL2;
            ExecTable[ISA.OpIndexes.ASM_SHLL8] = &_ASM_SHLL8;
            ExecTable[ISA.OpIndexes.ASM_SHLR] = &_ASM_SHLR;
            ExecTable[ISA.OpIndexes.ASM_SHLR16] = &_ASM_SHLR16;
            ExecTable[ISA.OpIndexes.ASM_SHLR2] = &_ASM_SHLR2;
            ExecTable[ISA.OpIndexes.ASM_SHLR8] = &_ASM_SHLR8;
            ExecTable[ISA.OpIndexes.ASM_SLEEP] = &_ASM_SLEEP;
            ExecTable[ISA.OpIndexes.ASM_STC] = &_ASM_STC;
            ExecTable[ISA.OpIndexes.ASM_STC_L] = &_ASM_STC_L;
            ExecTable[ISA.OpIndexes.ASM_STS] = &_ASM_STS;
            ExecTable[ISA.OpIndexes.ASM_STS_L] = &_ASM_STS_L;
            ExecTable[ISA.OpIndexes.ASM_SUB] = &_ASM_SUB;
            ExecTable[ISA.OpIndexes.ASM_SUBC] = &_ASM_SUBC;
            ExecTable[ISA.OpIndexes.ASM_SUBV] = &_ASM_SUBV;
            ExecTable[ISA.OpIndexes.ASM_SWAP_B] = &_ASM_SWAP_B;
            ExecTable[ISA.OpIndexes.ASM_SWAP_W] = &_ASM_SWAP_W;
            ExecTable[ISA.OpIndexes.ASM_TAS_B] = &_ASM_TAS_B;
            ExecTable[ISA.OpIndexes.ASM_TRAPA] = &_ASM_TRAPA;
            ExecTable[ISA.OpIndexes.ASM_TST] = &_ASM_TST;
            ExecTable[ISA.OpIndexes.ASM_TST_B] = &_ASM_TST_B;
            ExecTable[ISA.OpIndexes.ASM_XOR] = &_ASM_XOR;
            ExecTable[ISA.OpIndexes.ASM_XOR_B] = &_ASM_XOR_B;
            ExecTable[ISA.OpIndexes.ASM_XTRCT] = &_ASM_XTRCT;
        }
    }
}
