using ISA = PX86.M68000;
using System.Numerics;

namespace PX86.SEGAGenesisEmulator.M68000
{
    public unsafe partial class M68000
    {
        public delegate* managed<M68000, ref ISA.ICacheEntry, int>[] ExecTable = null!;

        private void InitializeExecTable()
        {
            ExecTable = new delegate* managed<M68000, ref ISA.ICacheEntry, int>[ISA.InstructionCount];
            ExecTable[ISA.OpIndexes.ASM_ABCD] = &_ASM_ABCD;
            ExecTable[ISA.OpIndexes.ASM_ADD] = &_ASM_ADD;
            ExecTable[ISA.OpIndexes.ASM_ADDA] = &_ASM_ADDA;
            ExecTable[ISA.OpIndexes.ASM_ADDI] = &_ASM_ADDI;
            ExecTable[ISA.OpIndexes.ASM_ADDQ] = &_ASM_ADDQ;
            ExecTable[ISA.OpIndexes.ASM_ADDX] = &_ASM_ADDX;
            ExecTable[ISA.OpIndexes.ASM_AND] = &_ASM_AND;
            ExecTable[ISA.OpIndexes.ASM_ANDI] = &_ASM_ANDI;
            ExecTable[ISA.OpIndexes.ASM_ASL] = &_ASM_ASL;
            ExecTable[ISA.OpIndexes.ASM_ASR] = &_ASM_ASR;
            ExecTable[ISA.OpIndexes.ASM_BCC] = &_ASM_BCC;
            ExecTable[ISA.OpIndexes.ASM_BCHG] = &_ASM_BCHG;
            ExecTable[ISA.OpIndexes.ASM_BCLR] = &_ASM_BCLR;
            ExecTable[ISA.OpIndexes.ASM_BRA] = &_ASM_BRA;
            ExecTable[ISA.OpIndexes.ASM_BSET] = &_ASM_BSET;
            ExecTable[ISA.OpIndexes.ASM_BSR] = &_ASM_BSR;
            ExecTable[ISA.OpIndexes.ASM_BTST] = &_ASM_BTST;
            ExecTable[ISA.OpIndexes.ASM_CHK] = &_ASM_CHK;
            ExecTable[ISA.OpIndexes.ASM_CLR] = &_ASM_CLR;
            ExecTable[ISA.OpIndexes.ASM_CMP] = &_ASM_CMP;
            ExecTable[ISA.OpIndexes.ASM_CMPA] = &_ASM_CMPA;
            ExecTable[ISA.OpIndexes.ASM_CMPI] = &_ASM_CMPI;
            ExecTable[ISA.OpIndexes.ASM_CMPM] = &_ASM_CMPM;
            ExecTable[ISA.OpIndexes.ASM_DBCC] = &_ASM_DBCC;
            ExecTable[ISA.OpIndexes.ASM_DIVS] = &_ASM_DIVS;
            ExecTable[ISA.OpIndexes.ASM_DIVU] = &_ASM_DIVU;
            ExecTable[ISA.OpIndexes.ASM_EOR] = &_ASM_EOR;
            ExecTable[ISA.OpIndexes.ASM_EORI] = &_ASM_EORI;
            ExecTable[ISA.OpIndexes.ASM_EXG] = &_ASM_EXG;
            ExecTable[ISA.OpIndexes.ASM_EXT] = &_ASM_EXT;
            ExecTable[ISA.OpIndexes.ASM_ILLEGAL] = &_ASM_ILLEGAL;
            ExecTable[ISA.OpIndexes.ASM_JMP] = &_ASM_JMP;
            ExecTable[ISA.OpIndexes.ASM_JSR] = &_ASM_JSR;
            ExecTable[ISA.OpIndexes.ASM_LEA] = &_ASM_LEA;
            ExecTable[ISA.OpIndexes.ASM_LINEA] = &_ASM_LINEA;
            ExecTable[ISA.OpIndexes.ASM_LINEF] = &_ASM_LINEF;
            ExecTable[ISA.OpIndexes.ASM_LINK] = &_ASM_LINK;
            ExecTable[ISA.OpIndexes.ASM_LSL] = &_ASM_LSL;
            ExecTable[ISA.OpIndexes.ASM_LSR] = &_ASM_LSR;
            ExecTable[ISA.OpIndexes.ASM_MOVE] = &_ASM_MOVE;
            ExecTable[ISA.OpIndexes.ASM_MOVEA] = &_ASM_MOVEA;
            ExecTable[ISA.OpIndexes.ASM_MOVEM] = &_ASM_MOVEM;
            ExecTable[ISA.OpIndexes.ASM_MOVEP] = &_ASM_MOVEP;
            ExecTable[ISA.OpIndexes.ASM_MOVEQ] = &_ASM_MOVEQ;
            ExecTable[ISA.OpIndexes.ASM_MOVESR] = &_ASM_MOVESR;
            ExecTable[ISA.OpIndexes.ASM_MOVEUSP] = &_ASM_MOVEUSP;
            ExecTable[ISA.OpIndexes.ASM_MULS] = &_ASM_MULS;
            ExecTable[ISA.OpIndexes.ASM_MULU] = &_ASM_MULU;
            ExecTable[ISA.OpIndexes.ASM_NBCD] = &_ASM_NBCD;
            ExecTable[ISA.OpIndexes.ASM_NEG] = &_ASM_NEG;
            ExecTable[ISA.OpIndexes.ASM_NEGX] = &_ASM_NEGX;
            ExecTable[ISA.OpIndexes.ASM_NOP] = &_ASM_NOP;
            ExecTable[ISA.OpIndexes.ASM_NOT] = &_ASM_NOT;
            ExecTable[ISA.OpIndexes.ASM_OR] = &_ASM_OR;
            ExecTable[ISA.OpIndexes.ASM_ORI] = &_ASM_ORI;
            ExecTable[ISA.OpIndexes.ASM_PEA] = &_ASM_PEA;
            ExecTable[ISA.OpIndexes.ASM_ROL] = &_ASM_ROL;
            ExecTable[ISA.OpIndexes.ASM_ROR] = &_ASM_ROR;
            ExecTable[ISA.OpIndexes.ASM_ROXL] = &_ASM_ROXL;
            ExecTable[ISA.OpIndexes.ASM_ROXR] = &_ASM_ROXR;
            ExecTable[ISA.OpIndexes.ASM_RTE] = &_ASM_RTE;
            ExecTable[ISA.OpIndexes.ASM_RTR] = &_ASM_RTR;
            ExecTable[ISA.OpIndexes.ASM_RTS] = &_ASM_RTS;
            ExecTable[ISA.OpIndexes.ASM_SBCD] = &_ASM_SBCD;
            ExecTable[ISA.OpIndexes.ASM_SCC] = &_ASM_SCC;
            ExecTable[ISA.OpIndexes.ASM_STOP] = &_ASM_STOP;
            ExecTable[ISA.OpIndexes.ASM_SUB] = &_ASM_SUB;
            ExecTable[ISA.OpIndexes.ASM_SUBA] = &_ASM_SUBA;
            ExecTable[ISA.OpIndexes.ASM_SUBI] = &_ASM_SUBI;
            ExecTable[ISA.OpIndexes.ASM_SUBQ] = &_ASM_SUBQ;
            ExecTable[ISA.OpIndexes.ASM_SUBX] = &_ASM_SUBX;
            ExecTable[ISA.OpIndexes.ASM_SWAP] = &_ASM_SWAP;
            ExecTable[ISA.OpIndexes.ASM_TAS] = &_ASM_TAS;
            ExecTable[ISA.OpIndexes.ASM_TRAP] = &_ASM_TRAP;
            ExecTable[ISA.OpIndexes.ASM_TRAPV] = &_ASM_TRAPV;
            ExecTable[ISA.OpIndexes.ASM_TST] = &_ASM_TST;
            ExecTable[ISA.OpIndexes.ASM_UNLK] = &_ASM_UNLK;
            ExecTable[ISA.OpIndexes.ASM_RESET] = &_ASM_RESET;
        }
    }
}
