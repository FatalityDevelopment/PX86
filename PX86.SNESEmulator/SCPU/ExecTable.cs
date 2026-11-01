using PX86;

namespace PX86.SNESEmulator.SCPU
{
    public unsafe partial class SCPU
    {
        public void InitializeExecTable()
        {
            ExecTable = new delegate* managed<SCPU, ref W65C816.ICacheEntry, int>[W65C816.Instructions.Length];

            for (int i = 0; i < ExecTable.Length; i++)
                ExecTable[i] = null;

            ExecTable[W65C816.OpIndexes.ASM_ADC] = &_ASM_ADC;
            ExecTable[W65C816.OpIndexes.ASM_AND] = &_ASM_AND;
            ExecTable[W65C816.OpIndexes.ASM_ASL] = &_ASM_ASL;
            ExecTable[W65C816.OpIndexes.ASM_BCC] = &_ASM_BCC;
            ExecTable[W65C816.OpIndexes.ASM_BCS] = &_ASM_BCS;
            ExecTable[W65C816.OpIndexes.ASM_BEQ] = &_ASM_BEQ;
            ExecTable[W65C816.OpIndexes.ASM_BIT] = &_ASM_BIT;
            ExecTable[W65C816.OpIndexes.ASM_BMI] = &_ASM_BMI;
            ExecTable[W65C816.OpIndexes.ASM_BNE] = &_ASM_BNE;
            ExecTable[W65C816.OpIndexes.ASM_BPL] = &_ASM_BPL;
            ExecTable[W65C816.OpIndexes.ASM_BRA] = &_ASM_BRA;
            ExecTable[W65C816.OpIndexes.ASM_BRK] = &_ASM_BRK;
            ExecTable[W65C816.OpIndexes.ASM_BRL] = &_ASM_BRL;
            ExecTable[W65C816.OpIndexes.ASM_BVC] = &_ASM_BVC;
            ExecTable[W65C816.OpIndexes.ASM_BVS] = &_ASM_BVS;
            ExecTable[W65C816.OpIndexes.ASM_CLC] = &_ASM_CLC;
            ExecTable[W65C816.OpIndexes.ASM_CLD] = &_ASM_CLD;
            ExecTable[W65C816.OpIndexes.ASM_CLI] = &_ASM_CLI;
            ExecTable[W65C816.OpIndexes.ASM_CLV] = &_ASM_CLV;
            ExecTable[W65C816.OpIndexes.ASM_CMP] = &_ASM_CMP;
            ExecTable[W65C816.OpIndexes.ASM_COP] = &_ASM_COP;
            ExecTable[W65C816.OpIndexes.ASM_CPX] = &_ASM_CPX;
            ExecTable[W65C816.OpIndexes.ASM_CPY] = &_ASM_CPY;
            ExecTable[W65C816.OpIndexes.ASM_DEC] = &_ASM_DEC;
            ExecTable[W65C816.OpIndexes.ASM_DEX] = &_ASM_DEX;
            ExecTable[W65C816.OpIndexes.ASM_DEY] = &_ASM_DEY;
            ExecTable[W65C816.OpIndexes.ASM_EOR] = &_ASM_EOR;
            ExecTable[W65C816.OpIndexes.ASM_INC] = &_ASM_INC;
            ExecTable[W65C816.OpIndexes.ASM_INX] = &_ASM_INX;
            ExecTable[W65C816.OpIndexes.ASM_INY] = &_ASM_INY;
            ExecTable[W65C816.OpIndexes.ASM_JML] = &_ASM_JML;
            ExecTable[W65C816.OpIndexes.ASM_JMP] = &_ASM_JMP;
            ExecTable[W65C816.OpIndexes.ASM_JSL] = &_ASM_JSL;
            ExecTable[W65C816.OpIndexes.ASM_JSR] = &_ASM_JSR;
            ExecTable[W65C816.OpIndexes.ASM_LDA] = &_ASM_LDA;
            ExecTable[W65C816.OpIndexes.ASM_LDX] = &_ASM_LDX;
            ExecTable[W65C816.OpIndexes.ASM_LDY] = &_ASM_LDY;
            ExecTable[W65C816.OpIndexes.ASM_LSR] = &_ASM_LSR;
            ExecTable[W65C816.OpIndexes.ASM_MVN] = &_ASM_MVN;
            ExecTable[W65C816.OpIndexes.ASM_MVP] = &_ASM_MVP;
            ExecTable[W65C816.OpIndexes.ASM_NOP] = &_ASM_NOP;
            ExecTable[W65C816.OpIndexes.ASM_ORA] = &_ASM_ORA;
            ExecTable[W65C816.OpIndexes.ASM_PEA] = &_ASM_PEA;
            ExecTable[W65C816.OpIndexes.ASM_PEI] = &_ASM_PEI;
            ExecTable[W65C816.OpIndexes.ASM_PER] = &_ASM_PER;
            ExecTable[W65C816.OpIndexes.ASM_PHA] = &_ASM_PHA;
            ExecTable[W65C816.OpIndexes.ASM_PHB] = &_ASM_PHB;
            ExecTable[W65C816.OpIndexes.ASM_PHD] = &_ASM_PHD;
            ExecTable[W65C816.OpIndexes.ASM_PHK] = &_ASM_PHK;
            ExecTable[W65C816.OpIndexes.ASM_PHP] = &_ASM_PHP;
            ExecTable[W65C816.OpIndexes.ASM_PHX] = &_ASM_PHX;
            ExecTable[W65C816.OpIndexes.ASM_PHY] = &_ASM_PHY;
            ExecTable[W65C816.OpIndexes.ASM_PLA] = &_ASM_PLA;
            ExecTable[W65C816.OpIndexes.ASM_PLB] = &_ASM_PLB;
            ExecTable[W65C816.OpIndexes.ASM_PLD] = &_ASM_PLD;
            ExecTable[W65C816.OpIndexes.ASM_PLP] = &_ASM_PLP;
            ExecTable[W65C816.OpIndexes.ASM_PLX] = &_ASM_PLX;
            ExecTable[W65C816.OpIndexes.ASM_PLY] = &_ASM_PLY;
            ExecTable[W65C816.OpIndexes.ASM_REP] = &_ASM_REP;
            ExecTable[W65C816.OpIndexes.ASM_ROL] = &_ASM_ROL;
            ExecTable[W65C816.OpIndexes.ASM_ROR] = &_ASM_ROR;
            ExecTable[W65C816.OpIndexes.ASM_RTI] = &_ASM_RTI;
            ExecTable[W65C816.OpIndexes.ASM_RTL] = &_ASM_RTL;
            ExecTable[W65C816.OpIndexes.ASM_RTS] = &_ASM_RTS;
            ExecTable[W65C816.OpIndexes.ASM_SBC] = &_ASM_SBC;
            ExecTable[W65C816.OpIndexes.ASM_SEC] = &_ASM_SEC;
            ExecTable[W65C816.OpIndexes.ASM_SED] = &_ASM_SED;
            ExecTable[W65C816.OpIndexes.ASM_SEI] = &_ASM_SEI;
            ExecTable[W65C816.OpIndexes.ASM_SEP] = &_ASM_SEP;
            ExecTable[W65C816.OpIndexes.ASM_STA] = &_ASM_STA;
            ExecTable[W65C816.OpIndexes.ASM_STP] = &_ASM_STP;
            ExecTable[W65C816.OpIndexes.ASM_STX] = &_ASM_STX;
            ExecTable[W65C816.OpIndexes.ASM_STY] = &_ASM_STY;
            ExecTable[W65C816.OpIndexes.ASM_STZ] = &_ASM_STZ;
            ExecTable[W65C816.OpIndexes.ASM_TAX] = &_ASM_TAX;
            ExecTable[W65C816.OpIndexes.ASM_TAY] = &_ASM_TAY;
            ExecTable[W65C816.OpIndexes.ASM_TCD] = &_ASM_TCD;
            ExecTable[W65C816.OpIndexes.ASM_TCS] = &_ASM_TCS;
            ExecTable[W65C816.OpIndexes.ASM_TDC] = &_ASM_TDC;
            ExecTable[W65C816.OpIndexes.ASM_TRB] = &_ASM_TRB;
            ExecTable[W65C816.OpIndexes.ASM_TSB] = &_ASM_TSB;
            ExecTable[W65C816.OpIndexes.ASM_TSC] = &_ASM_TSC;
            ExecTable[W65C816.OpIndexes.ASM_TSX] = &_ASM_TSX;
            ExecTable[W65C816.OpIndexes.ASM_TXA] = &_ASM_TXA;
            ExecTable[W65C816.OpIndexes.ASM_TXS] = &_ASM_TXS;
            ExecTable[W65C816.OpIndexes.ASM_TXY] = &_ASM_TXY;
            ExecTable[W65C816.OpIndexes.ASM_TYA] = &_ASM_TYA;
            ExecTable[W65C816.OpIndexes.ASM_TYX] = &_ASM_TYX;
            ExecTable[W65C816.OpIndexes.ASM_WAI] = &_ASM_WAI;
            ExecTable[W65C816.OpIndexes.ASM_WDM] = &_ASM_WDM;
            ExecTable[W65C816.OpIndexes.ASM_XBA] = &_ASM_XBA;
            ExecTable[W65C816.OpIndexes.ASM_XCE] = &_ASM_XCE;
        }
    }
}
