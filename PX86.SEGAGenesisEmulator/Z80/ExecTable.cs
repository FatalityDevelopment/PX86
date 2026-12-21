using ISA = PX86.Z80;
using System.Numerics;

namespace PX86.SEGAGenesisEmulator.Z80
{
    public unsafe partial class Z80
    {
        public delegate* managed<Z80, ref ISA.ICacheEntry, int>[] ExecTable = null!;

        private void InitializeExecTable()
        {
            ExecTable = new delegate* managed<Z80, ref ISA.ICacheEntry, int>[ISA.InstructionCount];
            ExecTable[ISA.OpIndexes.ASM_ADC] = &_ASM_ADC;
            ExecTable[ISA.OpIndexes.ASM_ADD] = &_ASM_ADD;
            ExecTable[ISA.OpIndexes.ASM_AND] = &_ASM_AND;
            ExecTable[ISA.OpIndexes.ASM_BIT] = &_ASM_BIT;
            ExecTable[ISA.OpIndexes.ASM_CALL] = &_ASM_CALL;
            ExecTable[ISA.OpIndexes.ASM_CCF] = &_ASM_CCF;
            ExecTable[ISA.OpIndexes.ASM_CP] = &_ASM_CP;
            ExecTable[ISA.OpIndexes.ASM_CPD] = &_ASM_CPD;
            ExecTable[ISA.OpIndexes.ASM_CPDR] = &_ASM_CPDR;
            ExecTable[ISA.OpIndexes.ASM_CPI] = &_ASM_CPI;
            ExecTable[ISA.OpIndexes.ASM_CPIR] = &_ASM_CPIR;
            ExecTable[ISA.OpIndexes.ASM_CPL] = &_ASM_CPL;
            ExecTable[ISA.OpIndexes.ASM_DAA] = &_ASM_DAA;
            ExecTable[ISA.OpIndexes.ASM_DEC] = &_ASM_DEC;
            ExecTable[ISA.OpIndexes.ASM_DI] = &_ASM_DI;
            ExecTable[ISA.OpIndexes.ASM_DJNZ] = &_ASM_DJNZ;
            ExecTable[ISA.OpIndexes.ASM_EI] = &_ASM_EI;
            ExecTable[ISA.OpIndexes.ASM_EX] = &_ASM_EX;
            ExecTable[ISA.OpIndexes.ASM_EXX] = &_ASM_EXX;
            ExecTable[ISA.OpIndexes.ASM_HALT] = &_ASM_HALT;
            ExecTable[ISA.OpIndexes.ASM_IM] = &_ASM_IM;
            ExecTable[ISA.OpIndexes.ASM_IN] = &_ASM_IN;
            ExecTable[ISA.OpIndexes.ASM_INC] = &_ASM_INC;
            ExecTable[ISA.OpIndexes.ASM_IND] = &_ASM_IND;
            ExecTable[ISA.OpIndexes.ASM_INDR] = &_ASM_INDR;
            ExecTable[ISA.OpIndexes.ASM_INI] = &_ASM_INI;
            ExecTable[ISA.OpIndexes.ASM_INIR] = &_ASM_INIR;
            ExecTable[ISA.OpIndexes.ASM_JP] = &_ASM_JP;
            ExecTable[ISA.OpIndexes.ASM_JR] = &_ASM_JR;
            ExecTable[ISA.OpIndexes.ASM_LD] = &_ASM_LD;
            ExecTable[ISA.OpIndexes.ASM_LDD] = &_ASM_LDD;
            ExecTable[ISA.OpIndexes.ASM_LDDR] = &_ASM_LDDR;
            ExecTable[ISA.OpIndexes.ASM_LDI] = &_ASM_LDI;
            ExecTable[ISA.OpIndexes.ASM_LDIR] = &_ASM_LDIR;
            ExecTable[ISA.OpIndexes.ASM_NEG] = &_ASM_NEG;
            ExecTable[ISA.OpIndexes.ASM_NOP] = &_ASM_NOP;
            ExecTable[ISA.OpIndexes.ASM_OR] = &_ASM_OR;
            ExecTable[ISA.OpIndexes.ASM_OTDR] = &_ASM_OTDR;
            ExecTable[ISA.OpIndexes.ASM_OTIR] = &_ASM_OTIR;
            ExecTable[ISA.OpIndexes.ASM_OUT] = &_ASM_OUT;
            ExecTable[ISA.OpIndexes.ASM_OUTD] = &_ASM_OUTD;
            ExecTable[ISA.OpIndexes.ASM_OUTI] = &_ASM_OUTI;
            ExecTable[ISA.OpIndexes.ASM_POP] = &_ASM_POP;
            ExecTable[ISA.OpIndexes.ASM_PUSH] = &_ASM_PUSH;
            ExecTable[ISA.OpIndexes.ASM_RES] = &_ASM_RES;
            ExecTable[ISA.OpIndexes.ASM_RET] = &_ASM_RET;
            ExecTable[ISA.OpIndexes.ASM_RETI] = &_ASM_RETI;
            ExecTable[ISA.OpIndexes.ASM_RETN] = &_ASM_RETN;
            ExecTable[ISA.OpIndexes.ASM_RL] = &_ASM_RL;
            ExecTable[ISA.OpIndexes.ASM_RLA] = &_ASM_RLA;
            ExecTable[ISA.OpIndexes.ASM_RLC] = &_ASM_RLC;
            ExecTable[ISA.OpIndexes.ASM_RLCA] = &_ASM_RLCA;
            ExecTable[ISA.OpIndexes.ASM_RLD] = &_ASM_RLD;
            ExecTable[ISA.OpIndexes.ASM_RR] = &_ASM_RR;
            ExecTable[ISA.OpIndexes.ASM_RRA] = &_ASM_RRA;
            ExecTable[ISA.OpIndexes.ASM_RRC] = &_ASM_RRC;
            ExecTable[ISA.OpIndexes.ASM_RRCA] = &_ASM_RRCA;
            ExecTable[ISA.OpIndexes.ASM_RRD] = &_ASM_RRD;
            ExecTable[ISA.OpIndexes.ASM_RST] = &_ASM_RST;
            ExecTable[ISA.OpIndexes.ASM_SBC] = &_ASM_SBC;
            ExecTable[ISA.OpIndexes.ASM_SCF] = &_ASM_SCF;
            ExecTable[ISA.OpIndexes.ASM_SET] = &_ASM_SET;
            ExecTable[ISA.OpIndexes.ASM_SLA] = &_ASM_SLA;
            ExecTable[ISA.OpIndexes.ASM_SLL] = &_ASM_SLL;
            ExecTable[ISA.OpIndexes.ASM_SRA] = &_ASM_SRA;
            ExecTable[ISA.OpIndexes.ASM_SRL] = &_ASM_SRL;
            ExecTable[ISA.OpIndexes.ASM_SUB] = &_ASM_SUB;
            ExecTable[ISA.OpIndexes.ASM_XOR] = &_ASM_XOR;
        }
    }
}
