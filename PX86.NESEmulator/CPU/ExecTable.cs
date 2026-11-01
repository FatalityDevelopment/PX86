using PX86;
namespace PX86.NESEmulator.CPU
{
    public sealed unsafe partial class CPU
    {
        // Operand formats for the 256 shared M6502 opcode definitions.
        // 0 implied, 1 immediate, 2 zero-page, 3 zp X, 4 zp Y, 5 absolute,
        // 6 absolute X, 7 absolute Y, 8 indexed-indirect, 9 indirect-indexed,
        // 10 indirect JMP, 11 relative branch, 12 accumulator.
        private static readonly byte[] Modes =
        [
            0, 8, 0, 8, 2, 2, 2, 2, 0, 1, 12, 1, 5, 5, 5, 5,
            11, 9, 0, 9, 3, 3, 3, 3, 0, 7, 0, 7, 6, 6, 6, 6,
            5, 8, 0, 8, 2, 2, 2, 2, 0, 1, 12, 1, 5, 5, 5, 5,
            11, 9, 0, 9, 3, 3, 3, 3, 0, 7, 0, 7, 6, 6, 6, 6,
            0, 8, 0, 8, 2, 2, 2, 2, 0, 1, 12, 1, 5, 5, 5, 5,
            11, 9, 0, 9, 3, 3, 3, 3, 0, 7, 0, 7, 6, 6, 6, 6,
            0, 8, 0, 8, 2, 2, 2, 2, 0, 1, 12, 1, 10, 5, 5, 5,
            11, 9, 0, 9, 3, 3, 3, 3, 0, 7, 0, 7, 6, 6, 6, 6,
            1, 8, 1, 8, 2, 2, 2, 2, 0, 1, 0, 1, 5, 5, 5, 5,
            11, 9, 0, 9, 3, 3, 4, 4, 0, 7, 0, 7, 6, 6, 7, 7,
            1, 8, 1, 8, 2, 2, 2, 2, 0, 1, 0, 1, 5, 5, 5, 5,
            11, 9, 0, 9, 3, 3, 4, 4, 0, 7, 0, 7, 6, 6, 7, 7,
            1, 8, 1, 8, 2, 2, 2, 2, 0, 1, 0, 1, 5, 5, 5, 5,
            11, 9, 0, 9, 3, 3, 3, 3, 0, 7, 0, 7, 6, 6, 6, 6,
            1, 8, 1, 8, 2, 2, 2, 2, 0, 1, 0, 1, 5, 5, 5, 5,
            11, 9, 0, 9, 3, 3, 3, 3, 0, 7, 0, 7, 6, 6, 6, 6,
        ];
        private static readonly byte[] BaseCycles =
        [
            7, 6, 2, 8, 3, 3, 5, 5, 3, 2, 2, 2, 4, 4, 6, 6,
            2, 5, 2, 8, 4, 4, 6, 6, 2, 4, 2, 7, 4, 4, 7, 7,
            6, 6, 2, 8, 3, 3, 5, 5, 4, 2, 2, 2, 4, 4, 6, 6,
            2, 5, 2, 8, 4, 4, 6, 6, 2, 4, 2, 7, 4, 4, 7, 7,
            6, 6, 2, 8, 3, 3, 5, 5, 3, 2, 2, 2, 3, 4, 6, 6,
            2, 5, 2, 8, 4, 4, 6, 6, 2, 4, 2, 7, 4, 4, 7, 7,
            6, 6, 2, 8, 3, 3, 5, 5, 4, 2, 2, 2, 5, 4, 6, 6,
            2, 5, 2, 8, 4, 4, 6, 6, 2, 4, 2, 7, 4, 4, 7, 7,
            2, 6, 2, 6, 3, 3, 3, 3, 2, 2, 2, 2, 4, 4, 4, 4,
            2, 6, 2, 6, 4, 4, 4, 4, 2, 5, 2, 5, 5, 5, 5, 5,
            2, 6, 2, 6, 3, 3, 3, 3, 2, 2, 2, 2, 4, 4, 4, 4,
            2, 5, 2, 5, 4, 4, 4, 4, 2, 4, 2, 4, 4, 4, 4, 4,
            2, 6, 2, 8, 3, 3, 5, 5, 2, 2, 2, 2, 4, 4, 6, 6,
            2, 5, 2, 8, 4, 4, 6, 6, 2, 4, 2, 7, 4, 4, 7, 7,
            2, 6, 2, 8, 3, 3, 5, 5, 2, 2, 2, 2, 4, 4, 6, 6,
            2, 5, 2, 8, 4, 4, 6, 6, 2, 4, 2, 7, 4, 4, 7, 7,
        ];
        public delegate* managed<CPU, ref M6502.ICacheEntry, int>[] ExecTable = null!;

        private void InitializeExecTable()
        {
            ExecTable = new delegate* managed<CPU, ref M6502.ICacheEntry, int>[M6502.Instructions.Length];
            ExecTable[M6502.OpIndexes.ASM_ADC] = &_ASM_ADC;
            ExecTable[M6502.OpIndexes.ASM_AHX] = &_ASM_AHX;
            ExecTable[M6502.OpIndexes.ASM_ALR] = &_ASM_ALR;
            ExecTable[M6502.OpIndexes.ASM_ANC] = &_ASM_ANC;
            ExecTable[M6502.OpIndexes.ASM_AND] = &_ASM_AND;
            ExecTable[M6502.OpIndexes.ASM_ARR] = &_ASM_ARR;
            ExecTable[M6502.OpIndexes.ASM_ASL] = &_ASM_ASL;
            ExecTable[M6502.OpIndexes.ASM_AXS] = &_ASM_AXS;
            ExecTable[M6502.OpIndexes.ASM_BCC] = &_ASM_BCC;
            ExecTable[M6502.OpIndexes.ASM_BCS] = &_ASM_BCS;
            ExecTable[M6502.OpIndexes.ASM_BEQ] = &_ASM_BEQ;
            ExecTable[M6502.OpIndexes.ASM_BIT] = &_ASM_BIT;
            ExecTable[M6502.OpIndexes.ASM_BMI] = &_ASM_BMI;
            ExecTable[M6502.OpIndexes.ASM_BNE] = &_ASM_BNE;
            ExecTable[M6502.OpIndexes.ASM_BPL] = &_ASM_BPL;
            ExecTable[M6502.OpIndexes.ASM_BRK] = &_ASM_BRK;
            ExecTable[M6502.OpIndexes.ASM_BVC] = &_ASM_BVC;
            ExecTable[M6502.OpIndexes.ASM_BVS] = &_ASM_BVS;
            ExecTable[M6502.OpIndexes.ASM_CLC] = &_ASM_CLC;
            ExecTable[M6502.OpIndexes.ASM_CLD] = &_ASM_CLD;
            ExecTable[M6502.OpIndexes.ASM_CLI] = &_ASM_CLI;
            ExecTable[M6502.OpIndexes.ASM_CLV] = &_ASM_CLV;
            ExecTable[M6502.OpIndexes.ASM_CMP] = &_ASM_CMP;
            ExecTable[M6502.OpIndexes.ASM_CPX] = &_ASM_CPX;
            ExecTable[M6502.OpIndexes.ASM_CPY] = &_ASM_CPY;
            ExecTable[M6502.OpIndexes.ASM_DCP] = &_ASM_DCP;
            ExecTable[M6502.OpIndexes.ASM_DEC] = &_ASM_DEC;
            ExecTable[M6502.OpIndexes.ASM_DEX] = &_ASM_DEX;
            ExecTable[M6502.OpIndexes.ASM_DEY] = &_ASM_DEY;
            ExecTable[M6502.OpIndexes.ASM_EOR] = &_ASM_EOR;
            ExecTable[M6502.OpIndexes.ASM_INC] = &_ASM_INC;
            ExecTable[M6502.OpIndexes.ASM_INX] = &_ASM_INX;
            ExecTable[M6502.OpIndexes.ASM_INY] = &_ASM_INY;
            ExecTable[M6502.OpIndexes.ASM_ISC] = &_ASM_ISC;
            ExecTable[M6502.OpIndexes.ASM_JMP] = &_ASM_JMP;
            ExecTable[M6502.OpIndexes.ASM_JSR] = &_ASM_JSR;
            ExecTable[M6502.OpIndexes.ASM_KIL] = &_ASM_KIL;
            ExecTable[M6502.OpIndexes.ASM_LAS] = &_ASM_LAS;
            ExecTable[M6502.OpIndexes.ASM_LAX] = &_ASM_LAX;
            ExecTable[M6502.OpIndexes.ASM_LDA] = &_ASM_LDA;
            ExecTable[M6502.OpIndexes.ASM_LDX] = &_ASM_LDX;
            ExecTable[M6502.OpIndexes.ASM_LDY] = &_ASM_LDY;
            ExecTable[M6502.OpIndexes.ASM_LSR] = &_ASM_LSR;
            ExecTable[M6502.OpIndexes.ASM_NOP] = &_ASM_NOP;
            ExecTable[M6502.OpIndexes.ASM_ORA] = &_ASM_ORA;
            ExecTable[M6502.OpIndexes.ASM_PHA] = &_ASM_PHA;
            ExecTable[M6502.OpIndexes.ASM_PHP] = &_ASM_PHP;
            ExecTable[M6502.OpIndexes.ASM_PLA] = &_ASM_PLA;
            ExecTable[M6502.OpIndexes.ASM_PLP] = &_ASM_PLP;
            ExecTable[M6502.OpIndexes.ASM_RLA] = &_ASM_RLA;
            ExecTable[M6502.OpIndexes.ASM_ROL] = &_ASM_ROL;
            ExecTable[M6502.OpIndexes.ASM_ROR] = &_ASM_ROR;
            ExecTable[M6502.OpIndexes.ASM_RRA] = &_ASM_RRA;
            ExecTable[M6502.OpIndexes.ASM_RTI] = &_ASM_RTI;
            ExecTable[M6502.OpIndexes.ASM_RTS] = &_ASM_RTS;
            ExecTable[M6502.OpIndexes.ASM_SAX] = &_ASM_SAX;
            ExecTable[M6502.OpIndexes.ASM_SBC] = &_ASM_SBC;
            ExecTable[M6502.OpIndexes.ASM_SEC] = &_ASM_SEC;
            ExecTable[M6502.OpIndexes.ASM_SED] = &_ASM_SED;
            ExecTable[M6502.OpIndexes.ASM_SEI] = &_ASM_SEI;
            ExecTable[M6502.OpIndexes.ASM_SHX] = &_ASM_SHX;
            ExecTable[M6502.OpIndexes.ASM_SHY] = &_ASM_SHY;
            ExecTable[M6502.OpIndexes.ASM_SLO] = &_ASM_SLO;
            ExecTable[M6502.OpIndexes.ASM_SRE] = &_ASM_SRE;
            ExecTable[M6502.OpIndexes.ASM_STA] = &_ASM_STA;
            ExecTable[M6502.OpIndexes.ASM_STX] = &_ASM_STX;
            ExecTable[M6502.OpIndexes.ASM_STY] = &_ASM_STY;
            ExecTable[M6502.OpIndexes.ASM_TAS] = &_ASM_TAS;
            ExecTable[M6502.OpIndexes.ASM_TAX] = &_ASM_TAX;
            ExecTable[M6502.OpIndexes.ASM_TAY] = &_ASM_TAY;
            ExecTable[M6502.OpIndexes.ASM_TSX] = &_ASM_TSX;
            ExecTable[M6502.OpIndexes.ASM_TXA] = &_ASM_TXA;
            ExecTable[M6502.OpIndexes.ASM_TXS] = &_ASM_TXS;
            ExecTable[M6502.OpIndexes.ASM_TYA] = &_ASM_TYA;
            ExecTable[M6502.OpIndexes.ASM_XAA] = &_ASM_XAA;
        }
    }
}
