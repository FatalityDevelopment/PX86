namespace PX86.NDSEmulator.ARM9
{
    public unsafe partial class ARM9
    {
        public delegate* managed<ARM9, ref ARM946ES.ICacheEntry, int>[] ExecTable = null!;

        private void InitializeExecTable()
        {
            ExecTable = new delegate* managed<ARM9, ref ARM946ES.ICacheEntry, int>[ARM946ES.InstructionCount];
            ExecTable[ARM946ES.OpIndexes.ASM_ADC] = &_ASM_ADC;
            ExecTable[ARM946ES.OpIndexes.ASM_ADD] = &_ASM_ADD;
            ExecTable[ARM946ES.OpIndexes.ASM_AND] = &_ASM_AND;
            ExecTable[ARM946ES.OpIndexes.ASM_ASR] = &_ASM_ASR;
            ExecTable[ARM946ES.OpIndexes.ASM_B] = &_ASM_B;
            ExecTable[ARM946ES.OpIndexes.ASM_BIC] = &_ASM_BIC;
            ExecTable[ARM946ES.OpIndexes.ASM_BKPT] = &_ASM_BKPT;
            ExecTable[ARM946ES.OpIndexes.ASM_BL] = &_ASM_BL;
            ExecTable[ARM946ES.OpIndexes.ASM_BLX] = &_ASM_BLX;
            ExecTable[ARM946ES.OpIndexes.ASM_BX] = &_ASM_BX;
            ExecTable[ARM946ES.OpIndexes.ASM_CDP] = &UndefinedCoprocessor;
            ExecTable[ARM946ES.OpIndexes.ASM_CLZ] = &_ASM_CLZ;
            ExecTable[ARM946ES.OpIndexes.ASM_CMN] = &_ASM_CMN;
            ExecTable[ARM946ES.OpIndexes.ASM_CMP] = &_ASM_CMP;
            ExecTable[ARM946ES.OpIndexes.ASM_EOR] = &_ASM_EOR;
            ExecTable[ARM946ES.OpIndexes.ASM_LDC] = &UndefinedCoprocessor;
            ExecTable[ARM946ES.OpIndexes.ASM_LDM] = &_ASM_LDM;
            ExecTable[ARM946ES.OpIndexes.ASM_LDR] = &_ASM_LDR;
            ExecTable[ARM946ES.OpIndexes.ASM_LDRB] = &_ASM_LDRB;
            ExecTable[ARM946ES.OpIndexes.ASM_LDRD] = &_ASM_LDRD;
            ExecTable[ARM946ES.OpIndexes.ASM_LDRH] = &_ASM_LDRH;
            ExecTable[ARM946ES.OpIndexes.ASM_LDRSB] = &_ASM_LDRSB;
            ExecTable[ARM946ES.OpIndexes.ASM_LDRSH] = &_ASM_LDRSH;
            ExecTable[ARM946ES.OpIndexes.ASM_LSL] = &_ASM_LSL;
            ExecTable[ARM946ES.OpIndexes.ASM_LSR] = &_ASM_LSR;
            ExecTable[ARM946ES.OpIndexes.ASM_MCR] = &_ASM_MCR;
            ExecTable[ARM946ES.OpIndexes.ASM_MLA] = &_ASM_MLA;
            ExecTable[ARM946ES.OpIndexes.ASM_MOV] = &_ASM_MOV;
            ExecTable[ARM946ES.OpIndexes.ASM_MRC] = &_ASM_MRC;
            ExecTable[ARM946ES.OpIndexes.ASM_MRS] = &_ASM_MRS;
            ExecTable[ARM946ES.OpIndexes.ASM_MSR] = &_ASM_MSR;
            ExecTable[ARM946ES.OpIndexes.ASM_MUL] = &_ASM_MUL;
            ExecTable[ARM946ES.OpIndexes.ASM_MVN] = &_ASM_MVN;
            ExecTable[ARM946ES.OpIndexes.ASM_NEG] = &_ASM_NEG;
            ExecTable[ARM946ES.OpIndexes.ASM_ORR] = &_ASM_ORR;
            ExecTable[ARM946ES.OpIndexes.ASM_PLD] = &_ASM_PLD;
            ExecTable[ARM946ES.OpIndexes.ASM_POP] = &_ASM_POP;
            ExecTable[ARM946ES.OpIndexes.ASM_PUSH] = &_ASM_PUSH;
            ExecTable[ARM946ES.OpIndexes.ASM_QADD] = &_ASM_QADD;
            ExecTable[ARM946ES.OpIndexes.ASM_QDADD] = &_ASM_QDADD;
            ExecTable[ARM946ES.OpIndexes.ASM_QDSUB] = &_ASM_QDSUB;
            ExecTable[ARM946ES.OpIndexes.ASM_QSUB] = &_ASM_QSUB;
            ExecTable[ARM946ES.OpIndexes.ASM_ROR] = &_ASM_ROR;
            ExecTable[ARM946ES.OpIndexes.ASM_RSB] = &_ASM_RSB;
            ExecTable[ARM946ES.OpIndexes.ASM_RSC] = &_ASM_RSC;
            ExecTable[ARM946ES.OpIndexes.ASM_SBC] = &_ASM_SBC;
            ExecTable[ARM946ES.OpIndexes.ASM_SMLA] = &_ASM_SMLA;
            ExecTable[ARM946ES.OpIndexes.ASM_SMLAL] = &_ASM_SMLAL;
            ExecTable[ARM946ES.OpIndexes.ASM_SMLAW] = &_ASM_SMLAW;
            ExecTable[ARM946ES.OpIndexes.ASM_SMUL] = &_ASM_SMUL;
            ExecTable[ARM946ES.OpIndexes.ASM_SMULL] = &_ASM_SMULL;
            ExecTable[ARM946ES.OpIndexes.ASM_SMULW] = &_ASM_SMULW;
            ExecTable[ARM946ES.OpIndexes.ASM_STC] = &UndefinedCoprocessor;
            ExecTable[ARM946ES.OpIndexes.ASM_STM] = &_ASM_STM;
            ExecTable[ARM946ES.OpIndexes.ASM_STR] = &_ASM_STR;
            ExecTable[ARM946ES.OpIndexes.ASM_STRB] = &_ASM_STRB;
            ExecTable[ARM946ES.OpIndexes.ASM_STRD] = &_ASM_STRD;
            ExecTable[ARM946ES.OpIndexes.ASM_STRH] = &_ASM_STRH;
            ExecTable[ARM946ES.OpIndexes.ASM_SUB] = &_ASM_SUB;
            ExecTable[ARM946ES.OpIndexes.ASM_SWI] = &_ASM_SWI;
            ExecTable[ARM946ES.OpIndexes.ASM_SWP] = &_ASM_SWP;
            ExecTable[ARM946ES.OpIndexes.ASM_SWPB] = &_ASM_SWPB;
            ExecTable[ARM946ES.OpIndexes.ASM_TEQ] = &_ASM_TEQ;
            ExecTable[ARM946ES.OpIndexes.ASM_TST] = &_ASM_TST;
            ExecTable[ARM946ES.OpIndexes.ASM_UMLAL] = &_ASM_UMLAL;
            ExecTable[ARM946ES.OpIndexes.ASM_UMULL] = &_ASM_UMULL;
        }

        private static int UndefinedCoprocessor(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint oldStatus = *arm9.CPSR;
            arm9.SetStatus((oldStatus & ~(31u | T)) | 0x1Bu | I);
            *arm9.SPSR = oldStatus;
            arm9.GPr[LR].u32 = arm9.runState->Address;
            arm9.runState->Address = arm9.VectorBase + 4;
            return 0;
        }
    }
}
