using OpIndexes = global::PX86.R3000A.OpIndexes;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using static System.Net.Mime.MediaTypeNames;
using static System.Runtime.InteropServices.JavaScript.JSType;

using PX86;

using ICacheEntry = global::PX86.R3000A.ICacheEntry;
namespace PX86.PS2Emulator.IOP
{
    public unsafe partial class IOP
    {
        public delegate*<IOP, ref ICacheEntry, int>[] ExecTable = null!;

        public void InitializeExecTable()
        {
            ExecTable = new delegate*<IOP, ref ICacheEntry, int>[R3000A.Instructions.Length];

            ExecTable[global::PX86.R3000A.OpIndexes.ASM_ADD] = &_ASM_ADD;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_ADDI] = &_ASM_ADDI;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_ADDIU] = &_ASM_ADDIU;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_ADDU] = &_ASM_ADDU;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_AND] = &_ASM_AND;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_ANDI] = &_ASM_ANDI;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_BC0F] = &_ASM_BC0F;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_BC0T] = &_ASM_BC0T;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_BEQ] = &_ASM_BEQ;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_BGEZ] = &_ASM_BGEZ;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_BGEZAL] = &_ASM_BGEZAL;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_BGTZ] = &_ASM_BGTZ;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_BLEZ] = &_ASM_BLEZ;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_BLTZ] = &_ASM_BLTZ;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_BLTZAL] = &_ASM_BLTZAL;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_BNE] = &_ASM_BNE;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_BREAK] = &_ASM_BREAK;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_CACHE] = &_ASM_CACHE;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_DIV] = &_ASM_DIV;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_DIVU] = &_ASM_DIVU;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_J] = &_ASM_J;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_JAL] = &_ASM_JAL;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_JALR] = &_ASM_JALR;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_JR] = &_ASM_JR;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_LB] = &_ASM_LB;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_LBU] = &_ASM_LBU;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_LH] = &_ASM_LH;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_LHU] = &_ASM_LHU;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_LUI] = &_ASM_LUI;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_LW] = &_ASM_LW;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_LWL] = &_ASM_LWL;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_LWR] = &_ASM_LWR;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_MFC0] = &_ASM_MFC0;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_MFHI] = &_ASM_MFHI;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_MFLO] = &_ASM_MFLO;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_MTC0] = &_ASM_MTC0;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_MTHI] = &_ASM_MTHI;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_MTLO] = &_ASM_MTLO;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_MULT] = &_ASM_MULT;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_MULTU] = &_ASM_MULTU;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_NOR] = &_ASM_NOR;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_OR] = &_ASM_OR;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_ORI] = &_ASM_ORI;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_RFE] = &_ASM_RFE;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_SB] = &_ASM_SB;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_SH] = &_ASM_SH;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_SLL] = &_ASM_SLL;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_SLLV] = &_ASM_SLLV;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_SLT] = &_ASM_SLT;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_SLTI] = &_ASM_SLTI;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_SLTIU] = &_ASM_SLTIU;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_SLTU] = &_ASM_SLTU;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_SRA] = &_ASM_SRA;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_SRAV] = &_ASM_SRAV;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_SRL] = &_ASM_SRL;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_SRLV] = &_ASM_SRLV;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_SUB] = &_ASM_SUB;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_SUBU] = &_ASM_SUBU;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_SW] = &_ASM_SW;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_SWL] = &_ASM_SWL;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_SWR] = &_ASM_SWR;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_SYSCALL] = &_ASM_SYSCALL;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_TEQ] = &_ASM_TEQ;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_TEQI] = &_ASM_TEQI;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_TGE] = &_ASM_TGE;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_TGEI] = &_ASM_TGEI;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_TGEIU] = &_ASM_TGEIU;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_TGEU] = &_ASM_TGEU;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_TLT] = &_ASM_TLT;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_TLTI] = &_ASM_TLTI;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_TLTIU] = &_ASM_TLTIU;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_TLTU] = &_ASM_TLTU;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_TNE] = &_ASM_TNE;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_TNEI] = &_ASM_TNEI;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_XOR] = &_ASM_XOR;
            ExecTable[global::PX86.R3000A.OpIndexes.ASM_XORI] = &_ASM_XORI;

        }
    }
}
