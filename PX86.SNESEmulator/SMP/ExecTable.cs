using PX86;

namespace PX86.SNESEmulator.SMP
{
    public unsafe partial class SMP
    {
        private void InitializeExecTable()
        {
            ExecTable = new delegate* managed<SMP, ref SPC700.ICacheEntry, int>[SPC700.OpIndexes.Instr.Length];

            for (int i = 0; i < ExecTable.Length; i++)
                ExecTable[i] = &_ASM_UNIMPLEMENTED;

            ExecTable[SPC700.OpIndexes.ASM_ADC] = &_ASM_ADC;
            ExecTable[SPC700.OpIndexes.ASM_ADDW] = &_ASM_ADDW;
            ExecTable[SPC700.OpIndexes.ASM_AND] = &_ASM_AND;
            ExecTable[SPC700.OpIndexes.ASM_AND1] = &_ASM_AND1;
            ExecTable[SPC700.OpIndexes.ASM_ASL] = &_ASM_ASL;
            ExecTable[SPC700.OpIndexes.ASM_BBC] = &_ASM_BBC;
            ExecTable[SPC700.OpIndexes.ASM_BBS] = &_ASM_BBS;
            ExecTable[SPC700.OpIndexes.ASM_BCC] = &_ASM_BCC;
            ExecTable[SPC700.OpIndexes.ASM_BCS] = &_ASM_BCS;
            ExecTable[SPC700.OpIndexes.ASM_BEQ] = &_ASM_BEQ;
            ExecTable[SPC700.OpIndexes.ASM_BMI] = &_ASM_BMI;
            ExecTable[SPC700.OpIndexes.ASM_BNE] = &_ASM_BNE;
            ExecTable[SPC700.OpIndexes.ASM_BPL] = &_ASM_BPL;
            ExecTable[SPC700.OpIndexes.ASM_BRA] = &_ASM_BRA;
            ExecTable[SPC700.OpIndexes.ASM_BRK] = &_ASM_BRK;
            ExecTable[SPC700.OpIndexes.ASM_BVC] = &_ASM_BVC;
            ExecTable[SPC700.OpIndexes.ASM_BVS] = &_ASM_BVS;
            ExecTable[SPC700.OpIndexes.ASM_CALL] = &_ASM_CALL;
            ExecTable[SPC700.OpIndexes.ASM_CBNE] = &_ASM_CBNE;
            ExecTable[SPC700.OpIndexes.ASM_CLR1] = &_ASM_CLR1;
            ExecTable[SPC700.OpIndexes.ASM_CLRC] = &_ASM_CLRC;
            ExecTable[SPC700.OpIndexes.ASM_CLRP] = &_ASM_CLRP;
            ExecTable[SPC700.OpIndexes.ASM_CLRV] = &_ASM_CLRV;
            ExecTable[SPC700.OpIndexes.ASM_CMP] = &_ASM_CMP;
            ExecTable[SPC700.OpIndexes.ASM_CMPW] = &_ASM_CMPW;
            ExecTable[SPC700.OpIndexes.ASM_DAA] = &_ASM_DAA;
            ExecTable[SPC700.OpIndexes.ASM_DAS] = &_ASM_DAS;
            ExecTable[SPC700.OpIndexes.ASM_DBNZ] = &_ASM_DBNZ;
            ExecTable[SPC700.OpIndexes.ASM_DEC] = &_ASM_DEC;
            ExecTable[SPC700.OpIndexes.ASM_DECW] = &_ASM_DECW;
            ExecTable[SPC700.OpIndexes.ASM_DI] = &_ASM_DI;
            ExecTable[SPC700.OpIndexes.ASM_DIV] = &_ASM_DIV;
            ExecTable[SPC700.OpIndexes.ASM_EI] = &_ASM_EI;
            ExecTable[SPC700.OpIndexes.ASM_EOR] = &_ASM_EOR;
            ExecTable[SPC700.OpIndexes.ASM_EOR1] = &_ASM_EOR1;
            ExecTable[SPC700.OpIndexes.ASM_INC] = &_ASM_INC;
            ExecTable[SPC700.OpIndexes.ASM_INCW] = &_ASM_INCW;
            ExecTable[SPC700.OpIndexes.ASM_JMP] = &_ASM_JMP;
            ExecTable[SPC700.OpIndexes.ASM_LSR] = &_ASM_LSR;
            ExecTable[SPC700.OpIndexes.ASM_MOV] = &_ASM_MOV;
            ExecTable[SPC700.OpIndexes.ASM_MOV1] = &_ASM_MOV1;
            ExecTable[SPC700.OpIndexes.ASM_MOVW] = &_ASM_MOVW;
            ExecTable[SPC700.OpIndexes.ASM_MUL] = &_ASM_MUL;
            ExecTable[SPC700.OpIndexes.ASM_NOP] = &_ASM_NOP;
            ExecTable[SPC700.OpIndexes.ASM_NOT1] = &_ASM_NOT1;
            ExecTable[SPC700.OpIndexes.ASM_NOTC] = &_ASM_NOTC;
            ExecTable[SPC700.OpIndexes.ASM_OR] = &_ASM_OR;
            ExecTable[SPC700.OpIndexes.ASM_OR1] = &_ASM_OR1;
            ExecTable[SPC700.OpIndexes.ASM_PCALL] = &_ASM_PCALL;
            ExecTable[SPC700.OpIndexes.ASM_POP] = &_ASM_POP;
            ExecTable[SPC700.OpIndexes.ASM_PUSH] = &_ASM_PUSH;
            ExecTable[SPC700.OpIndexes.ASM_RET] = &_ASM_RET;
            ExecTable[SPC700.OpIndexes.ASM_RETI] = &_ASM_RETI;
            ExecTable[SPC700.OpIndexes.ASM_ROL] = &_ASM_ROL;
            ExecTable[SPC700.OpIndexes.ASM_ROR] = &_ASM_ROR;
            ExecTable[SPC700.OpIndexes.ASM_SBC] = &_ASM_SBC;
            ExecTable[SPC700.OpIndexes.ASM_SET1] = &_ASM_SET1;
            ExecTable[SPC700.OpIndexes.ASM_SETC] = &_ASM_SETC;
            ExecTable[SPC700.OpIndexes.ASM_SETP] = &_ASM_SETP;
            ExecTable[SPC700.OpIndexes.ASM_SLEEP] = &_ASM_SLEEP;
            ExecTable[SPC700.OpIndexes.ASM_STOP] = &_ASM_STOP;
            ExecTable[SPC700.OpIndexes.ASM_SUBW] = &_ASM_SUBW;
            ExecTable[SPC700.OpIndexes.ASM_TCALL] = &_ASM_TCALL;
            ExecTable[SPC700.OpIndexes.ASM_TCLR1] = &_ASM_TCLR1;
            ExecTable[SPC700.OpIndexes.ASM_TSET1] = &_ASM_TSET1;
            ExecTable[SPC700.OpIndexes.ASM_XCN] = &_ASM_XCN;
        }
    }
}
