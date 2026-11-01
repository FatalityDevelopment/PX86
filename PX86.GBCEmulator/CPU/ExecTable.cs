namespace PX86.GBCEmulator.CPU
{
    public sealed unsafe partial class CPU
    {
        private void InitializeExecTable()
        {
            ExecTable = new delegate* managed<CPU, ref SM83.ICacheEntry, int>[44];
            ExecTable[SM83.OpIndexes.ASM_ADC] = &_ASM_ADC;
            ExecTable[SM83.OpIndexes.ASM_ADD] = &_ASM_ADD;
            ExecTable[SM83.OpIndexes.ASM_AND] = &_ASM_AND;
            ExecTable[SM83.OpIndexes.ASM_BIT] = &_ASM_BIT;
            ExecTable[SM83.OpIndexes.ASM_CALL] = &_ASM_CALL;
            ExecTable[SM83.OpIndexes.ASM_CCF] = &_ASM_CCF;
            ExecTable[SM83.OpIndexes.ASM_CP] = &_ASM_CP;
            ExecTable[SM83.OpIndexes.ASM_CPL] = &_ASM_CPL;
            ExecTable[SM83.OpIndexes.ASM_DAA] = &_ASM_DAA;
            ExecTable[SM83.OpIndexes.ASM_DEC] = &_ASM_DEC;
            ExecTable[SM83.OpIndexes.ASM_DI] = &_ASM_DI;
            ExecTable[SM83.OpIndexes.ASM_EI] = &_ASM_EI;
            ExecTable[SM83.OpIndexes.ASM_HALT] = &_ASM_HALT;
            ExecTable[SM83.OpIndexes.ASM_INC] = &_ASM_INC;
            ExecTable[SM83.OpIndexes.ASM_JP] = &_ASM_JP;
            ExecTable[SM83.OpIndexes.ASM_JR] = &_ASM_JR;
            ExecTable[SM83.OpIndexes.ASM_LD] = &_ASM_LD;
            ExecTable[SM83.OpIndexes.ASM_LDH] = &_ASM_LDH;
            ExecTable[SM83.OpIndexes.ASM_NOP] = &_ASM_NOP;
            ExecTable[SM83.OpIndexes.ASM_OR] = &_ASM_OR;
            ExecTable[SM83.OpIndexes.ASM_POP] = &_ASM_POP;
            ExecTable[SM83.OpIndexes.ASM_PUSH] = &_ASM_PUSH;
            ExecTable[SM83.OpIndexes.ASM_RES] = &_ASM_RES;
            ExecTable[SM83.OpIndexes.ASM_RET] = &_ASM_RET;
            ExecTable[SM83.OpIndexes.ASM_RETI] = &_ASM_RETI;
            ExecTable[SM83.OpIndexes.ASM_RL] = &_ASM_RL;
            ExecTable[SM83.OpIndexes.ASM_RLA] = &_ASM_RLA;
            ExecTable[SM83.OpIndexes.ASM_RLC] = &_ASM_RLC;
            ExecTable[SM83.OpIndexes.ASM_RLCA] = &_ASM_RLCA;
            ExecTable[SM83.OpIndexes.ASM_RR] = &_ASM_RR;
            ExecTable[SM83.OpIndexes.ASM_RRA] = &_ASM_RRA;
            ExecTable[SM83.OpIndexes.ASM_RRC] = &_ASM_RRC;
            ExecTable[SM83.OpIndexes.ASM_RRCA] = &_ASM_RRCA;
            ExecTable[SM83.OpIndexes.ASM_RST] = &_ASM_RST;
            ExecTable[SM83.OpIndexes.ASM_SBC] = &_ASM_SBC;
            ExecTable[SM83.OpIndexes.ASM_SCF] = &_ASM_SCF;
            ExecTable[SM83.OpIndexes.ASM_SET] = &_ASM_SET;
            ExecTable[SM83.OpIndexes.ASM_SLA] = &_ASM_SLA;
            ExecTable[SM83.OpIndexes.ASM_SRA] = &_ASM_SRA;
            ExecTable[SM83.OpIndexes.ASM_SRL] = &_ASM_SRL;
            ExecTable[SM83.OpIndexes.ASM_STOP] = &_ASM_STOP;
            ExecTable[SM83.OpIndexes.ASM_SUB] = &_ASM_SUB;
            ExecTable[SM83.OpIndexes.ASM_SWAP] = &_ASM_SWAP;
            ExecTable[SM83.OpIndexes.ASM_XOR] = &_ASM_XOR;
        }
    }
}

