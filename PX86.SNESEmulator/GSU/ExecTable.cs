using PX86;

namespace PX86.SNESEmulator.GSU
{
    public sealed unsafe partial class GSUProcessor
    {
        public delegate* managed<GSUProcessor, byte, int>[] ExecTable = null!;

        public void InitializeExecTable()
        {
            ExecTable = new delegate* managed<GSUProcessor, byte, int>[PX86.GSU.Instructions.Length];
            ExecTable[PX86.GSU.OpIndexes.ASM_ADC] = &_ASM_ADC;
            ExecTable[PX86.GSU.OpIndexes.ASM_ADD] = &_ASM_ADD;
            ExecTable[PX86.GSU.OpIndexes.ASM_ALT1] = &_ASM_ALT1;
            ExecTable[PX86.GSU.OpIndexes.ASM_ALT2] = &_ASM_ALT2;
            ExecTable[PX86.GSU.OpIndexes.ASM_ALT3] = &_ASM_ALT3;
            ExecTable[PX86.GSU.OpIndexes.ASM_AND] = &_ASM_AND;
            ExecTable[PX86.GSU.OpIndexes.ASM_ASR] = &_ASM_ASR;
            ExecTable[PX86.GSU.OpIndexes.ASM_BCC] = &_ASM_BCC;
            ExecTable[PX86.GSU.OpIndexes.ASM_BCS] = &_ASM_BCS;
            ExecTable[PX86.GSU.OpIndexes.ASM_BEQ] = &_ASM_BEQ;
            ExecTable[PX86.GSU.OpIndexes.ASM_BGE] = &_ASM_BGE;
            ExecTable[PX86.GSU.OpIndexes.ASM_BIC] = &_ASM_BIC;
            ExecTable[PX86.GSU.OpIndexes.ASM_BLT] = &_ASM_BLT;
            ExecTable[PX86.GSU.OpIndexes.ASM_BMI] = &_ASM_BMI;
            ExecTable[PX86.GSU.OpIndexes.ASM_BNE] = &_ASM_BNE;
            ExecTable[PX86.GSU.OpIndexes.ASM_BPL] = &_ASM_BPL;
            ExecTable[PX86.GSU.OpIndexes.ASM_BRA] = &_ASM_BRA;
            ExecTable[PX86.GSU.OpIndexes.ASM_BVC] = &_ASM_BVC;
            ExecTable[PX86.GSU.OpIndexes.ASM_BVS] = &_ASM_BVS;
            ExecTable[PX86.GSU.OpIndexes.ASM_CACHE] = &_ASM_CACHE;
            ExecTable[PX86.GSU.OpIndexes.ASM_CMODE] = &_ASM_CMODE;
            ExecTable[PX86.GSU.OpIndexes.ASM_CMP] = &_ASM_CMP;
            ExecTable[PX86.GSU.OpIndexes.ASM_COLOR] = &_ASM_COLOR;
            ExecTable[PX86.GSU.OpIndexes.ASM_DEC] = &_ASM_DEC;
            ExecTable[PX86.GSU.OpIndexes.ASM_DIV2] = &_ASM_DIV2;
            ExecTable[PX86.GSU.OpIndexes.ASM_FMULT] = &_ASM_FMULT;
            ExecTable[PX86.GSU.OpIndexes.ASM_FROM] = &_ASM_FROM;
            ExecTable[PX86.GSU.OpIndexes.ASM_GETB] = &_ASM_GETB;
            ExecTable[PX86.GSU.OpIndexes.ASM_GETBH] = &_ASM_GETBH;
            ExecTable[PX86.GSU.OpIndexes.ASM_GETBL] = &_ASM_GETBL;
            ExecTable[PX86.GSU.OpIndexes.ASM_GETBS] = &_ASM_GETBS;
            ExecTable[PX86.GSU.OpIndexes.ASM_GETC] = &_ASM_GETC;
            ExecTable[PX86.GSU.OpIndexes.ASM_HIB] = &_ASM_HIB;
            ExecTable[PX86.GSU.OpIndexes.ASM_IBT] = &_ASM_IBT;
            ExecTable[PX86.GSU.OpIndexes.ASM_INC] = &_ASM_INC;
            ExecTable[PX86.GSU.OpIndexes.ASM_IWT] = &_ASM_IWT;
            ExecTable[PX86.GSU.OpIndexes.ASM_JMP] = &_ASM_JMP;
            ExecTable[PX86.GSU.OpIndexes.ASM_LDB] = &_ASM_LDB;
            ExecTable[PX86.GSU.OpIndexes.ASM_LDW] = &_ASM_LDW;
            ExecTable[PX86.GSU.OpIndexes.ASM_LINK] = &_ASM_LINK;
            ExecTable[PX86.GSU.OpIndexes.ASM_LJMP] = &_ASM_LJMP;
            ExecTable[PX86.GSU.OpIndexes.ASM_LM] = &_ASM_LM;
            ExecTable[PX86.GSU.OpIndexes.ASM_LMS] = &_ASM_LMS;
            ExecTable[PX86.GSU.OpIndexes.ASM_LMULT] = &_ASM_LMULT;
            ExecTable[PX86.GSU.OpIndexes.ASM_LOB] = &_ASM_LOB;
            ExecTable[PX86.GSU.OpIndexes.ASM_LOOP] = &_ASM_LOOP;
            ExecTable[PX86.GSU.OpIndexes.ASM_LSR] = &_ASM_LSR;
            ExecTable[PX86.GSU.OpIndexes.ASM_MERGE] = &_ASM_MERGE;
            ExecTable[PX86.GSU.OpIndexes.ASM_MOVE] = &_ASM_MOVE;
            ExecTable[PX86.GSU.OpIndexes.ASM_MOVES] = &_ASM_MOVES;
            ExecTable[PX86.GSU.OpIndexes.ASM_MULT] = &_ASM_MULT;
            ExecTable[PX86.GSU.OpIndexes.ASM_NOP] = &_ASM_NOP;
            ExecTable[PX86.GSU.OpIndexes.ASM_NOT] = &_ASM_NOT;
            ExecTable[PX86.GSU.OpIndexes.ASM_OR] = &_ASM_OR;
            ExecTable[PX86.GSU.OpIndexes.ASM_PLOT] = &_ASM_PLOT;
            ExecTable[PX86.GSU.OpIndexes.ASM_RAMB] = &_ASM_RAMB;
            ExecTable[PX86.GSU.OpIndexes.ASM_ROL] = &_ASM_ROL;
            ExecTable[PX86.GSU.OpIndexes.ASM_ROMB] = &_ASM_ROMB;
            ExecTable[PX86.GSU.OpIndexes.ASM_ROR] = &_ASM_ROR;
            ExecTable[PX86.GSU.OpIndexes.ASM_RPIX] = &_ASM_RPIX;
            ExecTable[PX86.GSU.OpIndexes.ASM_SBC] = &_ASM_SBC;
            ExecTable[PX86.GSU.OpIndexes.ASM_SBK] = &_ASM_SBK;
            ExecTable[PX86.GSU.OpIndexes.ASM_SEX] = &_ASM_SEX;
            ExecTable[PX86.GSU.OpIndexes.ASM_SM] = &_ASM_SM;
            ExecTable[PX86.GSU.OpIndexes.ASM_SMS] = &_ASM_SMS;
            ExecTable[PX86.GSU.OpIndexes.ASM_STB] = &_ASM_STB;
            ExecTable[PX86.GSU.OpIndexes.ASM_STOP] = &_ASM_STOP;
            ExecTable[PX86.GSU.OpIndexes.ASM_STW] = &_ASM_STW;
            ExecTable[PX86.GSU.OpIndexes.ASM_SUB] = &_ASM_SUB;
            ExecTable[PX86.GSU.OpIndexes.ASM_SWAP] = &_ASM_SWAP;
            ExecTable[PX86.GSU.OpIndexes.ASM_TO] = &_ASM_TO;
            ExecTable[PX86.GSU.OpIndexes.ASM_UMULT] = &_ASM_UMULT;
            ExecTable[PX86.GSU.OpIndexes.ASM_WITH] = &_ASM_WITH;
            ExecTable[PX86.GSU.OpIndexes.ASM_XOR] = &_ASM_XOR;
        }
    }
}
