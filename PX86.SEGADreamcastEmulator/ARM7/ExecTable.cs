using ISA = PX86.ARMv3;

namespace PX86.SEGADreamcastEmulator.ARM7
{
    public unsafe partial class ARM7
    {
        private readonly delegate* managed<ARM7, ref ISA.ICacheEntry, int>[] ExecTable = new delegate* managed<ARM7, ref ISA.ICacheEntry, int>[ISA.InstructionCount];

        private void InitializeExecTable()
        {
            ExecTable[ISA.OpIndexes.ASM_ADC] = &_ASM_ADC;
            ExecTable[ISA.OpIndexes.ASM_ADD] = &_ASM_ADD;
            ExecTable[ISA.OpIndexes.ASM_AND] = &_ASM_AND;
            ExecTable[ISA.OpIndexes.ASM_B] = &_ASM_B;
            ExecTable[ISA.OpIndexes.ASM_BIC] = &_ASM_BIC;
            ExecTable[ISA.OpIndexes.ASM_BL] = &_ASM_BL;
            ExecTable[ISA.OpIndexes.ASM_CDP] = &UndefinedCoprocessor;
            ExecTable[ISA.OpIndexes.ASM_CMN] = &_ASM_CMN;
            ExecTable[ISA.OpIndexes.ASM_CMP] = &_ASM_CMP;
            ExecTable[ISA.OpIndexes.ASM_EOR] = &_ASM_EOR;
            ExecTable[ISA.OpIndexes.ASM_LDC] = &UndefinedCoprocessor;
            ExecTable[ISA.OpIndexes.ASM_LDM] = &_ASM_LDM;
            ExecTable[ISA.OpIndexes.ASM_LDR] = &_ASM_LDR;
            ExecTable[ISA.OpIndexes.ASM_LDRB] = &_ASM_LDRB;
            ExecTable[ISA.OpIndexes.ASM_MCR] = &UndefinedCoprocessor;
            ExecTable[ISA.OpIndexes.ASM_MLA] = &_ASM_MLA;
            ExecTable[ISA.OpIndexes.ASM_MOV] = &_ASM_MOV;
            ExecTable[ISA.OpIndexes.ASM_MRC] = &UndefinedCoprocessor;
            ExecTable[ISA.OpIndexes.ASM_MRS] = &_ASM_MRS;
            ExecTable[ISA.OpIndexes.ASM_MSR] = &_ASM_MSR;
            ExecTable[ISA.OpIndexes.ASM_MUL] = &_ASM_MUL;
            ExecTable[ISA.OpIndexes.ASM_MVN] = &_ASM_MVN;
            ExecTable[ISA.OpIndexes.ASM_ORR] = &_ASM_ORR;
            ExecTable[ISA.OpIndexes.ASM_RSB] = &_ASM_RSB;
            ExecTable[ISA.OpIndexes.ASM_RSC] = &_ASM_RSC;
            ExecTable[ISA.OpIndexes.ASM_SBC] = &_ASM_SBC;
            ExecTable[ISA.OpIndexes.ASM_SMLAL] = &_ASM_SMLAL;
            ExecTable[ISA.OpIndexes.ASM_SMULL] = &_ASM_SMULL;
            ExecTable[ISA.OpIndexes.ASM_STC] = &UndefinedCoprocessor;
            ExecTable[ISA.OpIndexes.ASM_STM] = &_ASM_STM;
            ExecTable[ISA.OpIndexes.ASM_STR] = &_ASM_STR;
            ExecTable[ISA.OpIndexes.ASM_STRB] = &_ASM_STRB;
            ExecTable[ISA.OpIndexes.ASM_SUB] = &_ASM_SUB;
            ExecTable[ISA.OpIndexes.ASM_SWI] = &_ASM_SWI;
            ExecTable[ISA.OpIndexes.ASM_SWP] = &_ASM_SWP;
            ExecTable[ISA.OpIndexes.ASM_SWPB] = &_ASM_SWPB;
            ExecTable[ISA.OpIndexes.ASM_TEQ] = &_ASM_TEQ;
            ExecTable[ISA.OpIndexes.ASM_TST] = &_ASM_TST;
            ExecTable[ISA.OpIndexes.ASM_UMLAL] = &_ASM_UMLAL;
            ExecTable[ISA.OpIndexes.ASM_UMULL] = &_ASM_UMULL;
        }
    }
}
