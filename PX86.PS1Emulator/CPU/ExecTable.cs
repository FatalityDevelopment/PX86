using ICacheEntry = PX86.R3000A.ICacheEntry;

namespace PX86.PS1Emulator.CPU
{
    public unsafe partial class CPU
    {
        public delegate*<CPU, ref ICacheEntry, int>[] ExecTable = null!;

        public void InitializeExecTable()
        {
            ExecTable = new delegate*<CPU, ref ICacheEntry, int>[R3000A.Instructions.Length];

            ExecTable[R3000A.OpIndexes.ASM_ADD] = &_ASM_ADD;
            ExecTable[R3000A.OpIndexes.ASM_ADDI] = &_ASM_ADDI;
            ExecTable[R3000A.OpIndexes.ASM_ADDIU] = &_ASM_ADDIU;
            ExecTable[R3000A.OpIndexes.ASM_ADDU] = &_ASM_ADDU;
            ExecTable[R3000A.OpIndexes.ASM_AND] = &_ASM_AND;
            ExecTable[R3000A.OpIndexes.ASM_ANDI] = &_ASM_ANDI;
            ExecTable[R3000A.OpIndexes.ASM_BC0F] = &_ASM_BC0F;
            ExecTable[R3000A.OpIndexes.ASM_BC0T] = &_ASM_BC0T;
            ExecTable[R3000A.OpIndexes.ASM_BEQ] = &_ASM_BEQ;
            ExecTable[R3000A.OpIndexes.ASM_BGEZ] = &_ASM_BGEZ;
            ExecTable[R3000A.OpIndexes.ASM_BGEZAL] = &_ASM_BGEZAL;
            ExecTable[R3000A.OpIndexes.ASM_BGTZ] = &_ASM_BGTZ;
            ExecTable[R3000A.OpIndexes.ASM_BLEZ] = &_ASM_BLEZ;
            ExecTable[R3000A.OpIndexes.ASM_BLTZ] = &_ASM_BLTZ;
            ExecTable[R3000A.OpIndexes.ASM_BLTZAL] = &_ASM_BLTZAL;
            ExecTable[R3000A.OpIndexes.ASM_BNE] = &_ASM_BNE;
            ExecTable[R3000A.OpIndexes.ASM_BREAK] = &_ASM_BREAK;
            ExecTable[R3000A.OpIndexes.ASM_CACHE] = &_ASM_CACHE;
            ExecTable[R3000A.OpIndexes.ASM_DIV] = &_ASM_DIV;
            ExecTable[R3000A.OpIndexes.ASM_DIVU] = &_ASM_DIVU;
            ExecTable[R3000A.OpIndexes.ASM_J] = &_ASM_J;
            ExecTable[R3000A.OpIndexes.ASM_JAL] = &_ASM_JAL;
            ExecTable[R3000A.OpIndexes.ASM_JALR] = &_ASM_JALR;
            ExecTable[R3000A.OpIndexes.ASM_JR] = &_ASM_JR;
            ExecTable[R3000A.OpIndexes.ASM_LB] = &_ASM_LB;
            ExecTable[R3000A.OpIndexes.ASM_LBU] = &_ASM_LBU;
            ExecTable[R3000A.OpIndexes.ASM_LH] = &_ASM_LH;
            ExecTable[R3000A.OpIndexes.ASM_LHU] = &_ASM_LHU;
            ExecTable[R3000A.OpIndexes.ASM_LUI] = &_ASM_LUI;
            ExecTable[R3000A.OpIndexes.ASM_LW] = &_ASM_LW;
            ExecTable[R3000A.OpIndexes.ASM_LWL] = &_ASM_LWL;
            ExecTable[R3000A.OpIndexes.ASM_LWR] = &_ASM_LWR;
            ExecTable[R3000A.OpIndexes.ASM_MFC0] = &_ASM_MFC0;
            ExecTable[R3000A.OpIndexes.ASM_MFHI] = &_ASM_MFHI;
            ExecTable[R3000A.OpIndexes.ASM_MFLO] = &_ASM_MFLO;
            ExecTable[R3000A.OpIndexes.ASM_MTC0] = &_ASM_MTC0;
            ExecTable[R3000A.OpIndexes.ASM_MTHI] = &_ASM_MTHI;
            ExecTable[R3000A.OpIndexes.ASM_MTLO] = &_ASM_MTLO;
            ExecTable[R3000A.OpIndexes.ASM_MULT] = &_ASM_MULT;
            ExecTable[R3000A.OpIndexes.ASM_MULTU] = &_ASM_MULTU;
            ExecTable[R3000A.OpIndexes.ASM_NOR] = &_ASM_NOR;
            ExecTable[R3000A.OpIndexes.ASM_OR] = &_ASM_OR;
            ExecTable[R3000A.OpIndexes.ASM_ORI] = &_ASM_ORI;
            ExecTable[R3000A.OpIndexes.ASM_RFE] = &_ASM_RFE;
            ExecTable[R3000A.OpIndexes.ASM_SB] = &_ASM_SB;
            ExecTable[R3000A.OpIndexes.ASM_SH] = &_ASM_SH;
            ExecTable[R3000A.OpIndexes.ASM_SLL] = &_ASM_SLL;
            ExecTable[R3000A.OpIndexes.ASM_SLLV] = &_ASM_SLLV;
            ExecTable[R3000A.OpIndexes.ASM_SLT] = &_ASM_SLT;
            ExecTable[R3000A.OpIndexes.ASM_SLTI] = &_ASM_SLTI;
            ExecTable[R3000A.OpIndexes.ASM_SLTIU] = &_ASM_SLTIU;
            ExecTable[R3000A.OpIndexes.ASM_SLTU] = &_ASM_SLTU;
            ExecTable[R3000A.OpIndexes.ASM_SRA] = &_ASM_SRA;
            ExecTable[R3000A.OpIndexes.ASM_SRAV] = &_ASM_SRAV;
            ExecTable[R3000A.OpIndexes.ASM_SRL] = &_ASM_SRL;
            ExecTable[R3000A.OpIndexes.ASM_SRLV] = &_ASM_SRLV;
            ExecTable[R3000A.OpIndexes.ASM_SUB] = &_ASM_SUB;
            ExecTable[R3000A.OpIndexes.ASM_SUBU] = &_ASM_SUBU;
            ExecTable[R3000A.OpIndexes.ASM_SW] = &_ASM_SW;
            ExecTable[R3000A.OpIndexes.ASM_SWL] = &_ASM_SWL;
            ExecTable[R3000A.OpIndexes.ASM_SWR] = &_ASM_SWR;
            ExecTable[R3000A.OpIndexes.ASM_SYSCALL] = &_ASM_SYSCALL;
            ExecTable[R3000A.OpIndexes.ASM_TEQ] = &_ASM_TEQ;
            ExecTable[R3000A.OpIndexes.ASM_TEQI] = &_ASM_TEQI;
            ExecTable[R3000A.OpIndexes.ASM_TGE] = &_ASM_TGE;
            ExecTable[R3000A.OpIndexes.ASM_TGEI] = &_ASM_TGEI;
            ExecTable[R3000A.OpIndexes.ASM_TGEIU] = &_ASM_TGEIU;
            ExecTable[R3000A.OpIndexes.ASM_TGEU] = &_ASM_TGEU;
            ExecTable[R3000A.OpIndexes.ASM_TLT] = &_ASM_TLT;
            ExecTable[R3000A.OpIndexes.ASM_TLTI] = &_ASM_TLTI;
            ExecTable[R3000A.OpIndexes.ASM_TLTIU] = &_ASM_TLTIU;
            ExecTable[R3000A.OpIndexes.ASM_TLTU] = &_ASM_TLTU;
            ExecTable[R3000A.OpIndexes.ASM_TNE] = &_ASM_TNE;
            ExecTable[R3000A.OpIndexes.ASM_TNEI] = &_ASM_TNEI;
            ExecTable[R3000A.OpIndexes.ASM_XOR] = &_ASM_XOR;
            ExecTable[R3000A.OpIndexes.ASM_XORI] = &_ASM_XORI;

        }
    }
}
