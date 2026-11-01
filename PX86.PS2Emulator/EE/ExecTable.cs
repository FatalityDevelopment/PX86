using PX86;
using PX86.PS2Emulator.Memory;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using static System.Net.Mime.MediaTypeNames;
using static System.Runtime.InteropServices.JavaScript.JSType;

namespace PX86.PS2Emulator.EE
{
    public unsafe partial class EE
    {
        public readonly unsafe delegate*<EE, ref R5900.ICacheEntry, int>[] ExecTable = new delegate*<EE, ref R5900.ICacheEntry, int>[]
        {
            &_ABS_S, &_ADD, &_ADD_S, &_ADDA_S, &_ADDI, &_ADDIU, &_ADDU, &_AND, &_ANDI, &_BC0F,
            &_BC0FL, &_BC0T, &_BC0TL, &_BC1F, &_BC1FL, &_BC1T, &_BC1TL, &_BEQ, &_BEQL, &_BGEZ,
            &_BGEZAL, &_BGEZALL, &_BGEZL, &_BGTZ, &_BGTZL, &_BLEZ, &_BLEZL, &_BLTZ, &_BLTZAL, &_BLTZALL,
            &_BLTZL, &_BNE, &_BNEL, &_BREAK, &_C_EQ_S, &_C_F_S, &_C_LE_S, &_C_LT_S, &_CACHE, &_CFC1,
            &_CTC1, &_CVT_S_W, &_CVT_W_S, &_DADD, &_DADDI, &_DADDIU, &_DADDU, &_DI, &_DIV, &_DIV_S,
            &_DIV1, &_DIVU, &_DIVU1, &_DSLL, &_DSLL32, &_DSLLV, &_DSRA, &_DSRA32, &_DSRAV, &_DSRL,
            &_DSRL32, &_DSRLV, &_DSUB, &_DSUBU, &_EI, &_ERET, &_J, &_JAL, &_JALR, &_JR,
            &_LB, &_LBU, &_LD, &_LDL, &_LDR, &_LH, &_LHU, &_LQ, &_LUI, &_LW,
            &_LWC1, &_LWL, &_LWR, &_LWU, &_MADD, &_MADD_S, &_MADD1, &_MADDA_S, &_MADDU, &_MADDU1,
            &_MAX_S, &_MFC0, &_MFC1, &_MFHI, &_MFHI1, &_MFLO, &_MFLO1, &_MFSA, &_MIN_S, &_MOV_S,
            &_MOVN, &_MOVZ, &_MSUB_S, &_MSUBA_S, &_MTC0, &_MTC1, &_MTHI, &_MTHI1, &_MTLO, &_MTLO1,
            &_MTSA, &_MTSAB, &_MTSAH, &_MUL_S, &_MULA_S, &_MULT, &_MULT1, &_MULTU, &_MULTU1, &_NEG_S,
            &_NOP, &_NOR, &_OR, &_ORI, &_PABSH, &_PABSW, &_PADDB, &_PADDH, &_PADDSB, &_PADDSH,
            &_PADDSW, &_PADDUB, &_PADDUH, &_PADDUW, &_PADDW, &_PADSBH, &_PAND, &_PCEQB, &_PCEQH, &_PCEQW,
            &_PCGTB, &_PCGTH, &_PCGTW, &_PCPYH, &_PCPYLD, &_PCPYUD, &_PDIVBW, &_PDIVUW, &_PDIVW, &_PEXCH,
            &_PEXCW, &_PEXEH, &_PEXEW, &_PEXT5, &_PEXTLB, &_PEXTLH, &_PEXTLW, &_PEXTUB, &_PEXTUH, &_PEXTUW,
            &_PHMADH, &_PHMSBH, &_PINTEH, &_PINTH, &_PLZCW, &_PMADDH, &_PMADDUW, &_PMADDW, &_PMAXH, &_PMAXW,
            &_PMFHI, &_PMFHL_LH, &_PMFHL_LW, &_PMFHL_SH, &_PMFHL_SLW, &_PMFHL_UW, &_PMFLO, &_PMINH, &_PMINW, &_PMSUBH,
            &_PMSUBW, &_PMTHI, &_PMTHL_LW, &_PMTLO, &_PMULTH, &_PMULTUW, &_PMULTW, &_PNOR, &_POR, &_PPAC5,
            &_PPACB, &_PPACH, &_PPACW, &_PREF, &_PREVH, &_PROT3W, &_PSLLH, &_PSLLVW, &_PSLLW, &_PSRAH,
            &_PSRAVW, &_PSRAW, &_PSRLH, &_PSRLVW, &_PSRLW, &_PSUBB, &_PSUBH, &_PSUBSB, &_PSUBSH, &_PSUBSW,
            &_PSUBUB, &_PSUBUH, &_PSUBUW, &_PSUBW, &_PXOR, &_QFSRV, &_RSQRT_S, &_SB, &_SD, &_SDL,
            &_SDR, &_SH, &_SLL, &_SLLV, &_SLT, &_SLTI, &_SLTIU, &_SLTU, &_SQ, &_SQRT_S,
            &_SRA, &_SRAV, &_SRL, &_SRLV, &_SUB, &_SUB_S, &_SUBA_S, &_SUBU, &_SW, &_SWC1,
            &_SWL, &_SWR, &_SYNC, &_SYNC_P, &_SYSCALL, &_TEQ, &_TEQI, &_TGE, &_TGEI, &_TGEIU,
            &_TGEU, &_TLBP, &_TLBR, &_TLBWI, &_TLBWR, &_TLT, &_TLTI, &_TLTIU, &_TLTU, &_TNE,
            &_TNEI, &_XOR, &_XORI
        };


        /*
        //public delegate*<EE, ref MIPSAsmStructure, int>[] ExecTable = null!;
        public delegate*<EE, ref ICacheEntry, int>[] ExecTable = null!;

        public void InitializeExecTable()
        {
            //ExecTable = new delegate*<EE, ref MIPSAsmStructure, int>[R5900.Instructions.Length];
            ExecTable = new delegate*<EE, ref ICacheEntry, int>[R5900.Instructions.Length];

            ExecTable[OpIndexes.ASM_ABS_S] = &_ABS_S;
            ExecTable[OpIndexes.ASM_ADD] = &_ADD;
            ExecTable[OpIndexes.ASM_ADD_S] = &_ADD_S;
            ExecTable[OpIndexes.ASM_ADDA_S] = &_ADDA_S;
            ExecTable[OpIndexes.ASM_ADDI] = &_ADDI;
            ExecTable[OpIndexes.ASM_ADDIU] = &_ADDIU;
            ExecTable[OpIndexes.ASM_ADDU] = &_ADDU;
            ExecTable[OpIndexes.ASM_AND] = &_AND;
            ExecTable[OpIndexes.ASM_ANDI] = &_ANDI;
            ExecTable[OpIndexes.ASM_BC0F] = &_BC0F;
            ExecTable[OpIndexes.ASM_BC0FL] = &_BC0FL;
            ExecTable[OpIndexes.ASM_BC0T] = &_BC0T;
            ExecTable[OpIndexes.ASM_BC0TL] = &_BC0TL;
            ExecTable[OpIndexes.ASM_BC1F] = &_BC1F;
            ExecTable[OpIndexes.ASM_BC1FL] = &_BC1FL;
            ExecTable[OpIndexes.ASM_BC1T] = &_BC1T;
            ExecTable[OpIndexes.ASM_BC1TL] = &_BC1TL;
            ExecTable[OpIndexes.ASM_BEQ] = &_BEQ;
            ExecTable[OpIndexes.ASM_BEQL] = &_BEQL;
            ExecTable[OpIndexes.ASM_BGEZ] = &_BGEZ;
            ExecTable[OpIndexes.ASM_BGEZAL] = &_BGEZAL;
            ExecTable[OpIndexes.ASM_BGEZALL] = &_BGEZALL;
            ExecTable[OpIndexes.ASM_BGEZL] = &_BGEZL;
            ExecTable[OpIndexes.ASM_BGTZ] = &_BGTZ;
            ExecTable[OpIndexes.ASM_BGTZL] = &_BGTZL;
            ExecTable[OpIndexes.ASM_BLEZ] = &_BLEZ;
            ExecTable[OpIndexes.ASM_BLEZL] = &_BLEZL;
            ExecTable[OpIndexes.ASM_BLTZ] = &_BLTZ;
            ExecTable[OpIndexes.ASM_BLTZAL] = &_BLTZAL;
            ExecTable[OpIndexes.ASM_BLTZALL] = &_BLTZALL;
            ExecTable[OpIndexes.ASM_BLTZL] = &_BLTZL;
            ExecTable[OpIndexes.ASM_BNE] = &_BNE;
            ExecTable[OpIndexes.ASM_BNEL] = &_BNEL;
            ExecTable[OpIndexes.ASM_BREAK] = &_BREAK;
            ExecTable[OpIndexes.ASM_C_EQ_S] = &_C_EQ_S;
            ExecTable[OpIndexes.ASM_C_F_S] = &_C_F_S;
            ExecTable[OpIndexes.ASM_C_LE_S] = &_C_LE_S;
            ExecTable[OpIndexes.ASM_C_LT_S] = &_C_LT_S;
            ExecTable[OpIndexes.ASM_CACHE] = &_CACHE;
            ExecTable[OpIndexes.ASM_CFC1] = &_CFC1;
            ExecTable[OpIndexes.ASM_CTC1] = &_CTC1;
            ExecTable[OpIndexes.ASM_CVT_S_W] = &_CVT_S_W;
            ExecTable[OpIndexes.ASM_CVT_W_S] = &_CVT_W_S;
            ExecTable[OpIndexes.ASM_DADD] = &_DADD;
            ExecTable[OpIndexes.ASM_DADDI] = &_DADDI;
            ExecTable[OpIndexes.ASM_DADDIU] = &_DADDIU;
            ExecTable[OpIndexes.ASM_DADDU] = &_DADDU;
            ExecTable[OpIndexes.ASM_DI] = &_DI;
            ExecTable[OpIndexes.ASM_DIV] = &_DIV;
            ExecTable[OpIndexes.ASM_DIV_S] = &_DIV_S;
            ExecTable[OpIndexes.ASM_DIV1] = &_DIV1;
            ExecTable[OpIndexes.ASM_DIVU] = &_DIVU;
            ExecTable[OpIndexes.ASM_DIVU1] = &_DIVU1;
            ExecTable[OpIndexes.ASM_DSLL] = &_DSLL;
            ExecTable[OpIndexes.ASM_DSLL32] = &_DSLL32;
            ExecTable[OpIndexes.ASM_DSLLV] = &_DSLLV;
            ExecTable[OpIndexes.ASM_DSRA] = &_DSRA;
            ExecTable[OpIndexes.ASM_DSRA32] = &_DSRA32;
            ExecTable[OpIndexes.ASM_DSRAV] = &_DSRAV;
            ExecTable[OpIndexes.ASM_DSRL] = &_DSRL;
            ExecTable[OpIndexes.ASM_DSRL32] = &_DSRL32;
            ExecTable[OpIndexes.ASM_DSRLV] = &_DSRLV;
            ExecTable[OpIndexes.ASM_DSUB] = &_DSUB;
            ExecTable[OpIndexes.ASM_DSUBU] = &_DSUBU;
            ExecTable[OpIndexes.ASM_EI] = &_EI;
            ExecTable[OpIndexes.ASM_ERET] = &_ERET;
            ExecTable[OpIndexes.ASM_J] = &_J;
            ExecTable[OpIndexes.ASM_JAL] = &_JAL;
            ExecTable[OpIndexes.ASM_JALR] = &_JALR;
            ExecTable[OpIndexes.ASM_JR] = &_JR;
            ExecTable[OpIndexes.ASM_LB] = &_LB;
            ExecTable[OpIndexes.ASM_LBU] = &_LBU;
            ExecTable[OpIndexes.ASM_LD] = &_LD;
            ExecTable[OpIndexes.ASM_LDL] = &_LDL;
            ExecTable[OpIndexes.ASM_LDR] = &_LDR;
            ExecTable[OpIndexes.ASM_LH] = &_LH;
            ExecTable[OpIndexes.ASM_LHU] = &_LHU;
            ExecTable[OpIndexes.ASM_LQ] = &_LQ;
            ExecTable[OpIndexes.ASM_LUI] = &_LUI;
            ExecTable[OpIndexes.ASM_LW] = &_LW;
            ExecTable[OpIndexes.ASM_LWC1] = &_LWC1;
            ExecTable[OpIndexes.ASM_LWL] = &_LWL;
            ExecTable[OpIndexes.ASM_LWR] = &_LWR;
            ExecTable[OpIndexes.ASM_LWU] = &_LWU;
            ExecTable[OpIndexes.ASM_MADD] = &_MADD;
            ExecTable[OpIndexes.ASM_MADD_S] = &_MADD_S;
            ExecTable[OpIndexes.ASM_MADD1] = &_MADD1;
            ExecTable[OpIndexes.ASM_MADDA_S] = &_MADDA_S;
            ExecTable[OpIndexes.ASM_MADDU] = &_MADDU;
            ExecTable[OpIndexes.ASM_MADDU1] = &_MADDU1;
            ExecTable[OpIndexes.ASM_MAX_S] = &_MAX_S;
            ExecTable[OpIndexes.ASM_MFC0] = &_MFC0;
            ExecTable[OpIndexes.ASM_MFC1] = &_MFC1;
            ExecTable[OpIndexes.ASM_MFHI] = &_MFHI;
            ExecTable[OpIndexes.ASM_MFHI1] = &_MFHI1;
            ExecTable[OpIndexes.ASM_MFLO] = &_MFLO;
            ExecTable[OpIndexes.ASM_MFLO1] = &_MFLO1;
            ExecTable[OpIndexes.ASM_MFSA] = &_MFSA;
            ExecTable[OpIndexes.ASM_MIN_S] = &_MIN_S;
            ExecTable[OpIndexes.ASM_MOV_S] = &_MOV_S;
            ExecTable[OpIndexes.ASM_MOVN] = &_MOVN;
            ExecTable[OpIndexes.ASM_MOVZ] = &_MOVZ;
            ExecTable[OpIndexes.ASM_MSUB_S] = &_MSUB_S;
            ExecTable[OpIndexes.ASM_MSUBA_S] = &_MSUBA_S;
            ExecTable[OpIndexes.ASM_MTC0] = &_MTC0;
            ExecTable[OpIndexes.ASM_MTC1] = &_MTC1;
            ExecTable[OpIndexes.ASM_MTHI] = &_MTHI;
            ExecTable[OpIndexes.ASM_MTHI1] = &_MTHI1;
            ExecTable[OpIndexes.ASM_MTLO] = &_MTLO;
            ExecTable[OpIndexes.ASM_MTLO1] = &_MTLO1;
            ExecTable[OpIndexes.ASM_MTSA] = &_MTSA;
            ExecTable[OpIndexes.ASM_MTSAB] = &_MTSAB;
            ExecTable[OpIndexes.ASM_MTSAH] = &_MTSAH;
            ExecTable[OpIndexes.ASM_MUL_S] = &_MUL_S;
            ExecTable[OpIndexes.ASM_MULA_S] = &_MULA_S;
            ExecTable[OpIndexes.ASM_MULT] = &_MULT;
            ExecTable[OpIndexes.ASM_MULT1] = &_MULT1;
            ExecTable[OpIndexes.ASM_MULTU] = &_MULTU;
            ExecTable[OpIndexes.ASM_MULTU1] = &_MULTU1;
            ExecTable[OpIndexes.ASM_NEG_S] = &_NEG_S;
            ExecTable[OpIndexes.ASM_NOP] = &_NOP;
            ExecTable[OpIndexes.ASM_NOR] = &_NOR;
            ExecTable[OpIndexes.ASM_OR] = &_OR;
            ExecTable[OpIndexes.ASM_ORI] = &_ORI;
            ExecTable[OpIndexes.ASM_PABSH] = &_PABSH;
            ExecTable[OpIndexes.ASM_PABSW] = &_PABSW;
            ExecTable[OpIndexes.ASM_PADDB] = &_PADDB;
            ExecTable[OpIndexes.ASM_PADDH] = &_PADDH;
            ExecTable[OpIndexes.ASM_PADDSB] = &_PADDSB;
            ExecTable[OpIndexes.ASM_PADDSH] = &_PADDSH;
            ExecTable[OpIndexes.ASM_PADDSW] = &_PADDSW;
            ExecTable[OpIndexes.ASM_PADDUB] = &_PADDUB;
            ExecTable[OpIndexes.ASM_PADDUH] = &_PADDUH;
            ExecTable[OpIndexes.ASM_PADDUW] = &_PADDUW;
            ExecTable[OpIndexes.ASM_PADDW] = &_PADDW;
            ExecTable[OpIndexes.ASM_PADSBH] = &_PADSBH;
            ExecTable[OpIndexes.ASM_PAND] = &_PAND;
            ExecTable[OpIndexes.ASM_PCEQB] = &_PCEQB;
            ExecTable[OpIndexes.ASM_PCEQH] = &_PCEQH;
            ExecTable[OpIndexes.ASM_PCEQW] = &_PCEQW;
            ExecTable[OpIndexes.ASM_PCGTB] = &_PCGTB;
            ExecTable[OpIndexes.ASM_PCGTH] = &_PCGTH;
            ExecTable[OpIndexes.ASM_PCGTW] = &_PCGTW;
            ExecTable[OpIndexes.ASM_PCPYH] = &_PCPYH;
            ExecTable[OpIndexes.ASM_PCPYLD] = &_PCPYLD;
            ExecTable[OpIndexes.ASM_PCPYUD] = &_PCPYUD;
            ExecTable[OpIndexes.ASM_PDIVBW] = &_PDIVBW;
            ExecTable[OpIndexes.ASM_PDIVUW] = &_PDIVUW;
            ExecTable[OpIndexes.ASM_PDIVW] = &_PDIVW;
            ExecTable[OpIndexes.ASM_PEXCH] = &_PEXCH;
            ExecTable[OpIndexes.ASM_PEXCW] = &_PEXCW;
            ExecTable[OpIndexes.ASM_PEXEH] = &_PEXEH;
            ExecTable[OpIndexes.ASM_PEXEW] = &_PEXEW;
            ExecTable[OpIndexes.ASM_PEXT5] = &_PEXT5;
            ExecTable[OpIndexes.ASM_PEXTLB] = &_PEXTLB;
            ExecTable[OpIndexes.ASM_PEXTLH] = &_PEXTLH;
            ExecTable[OpIndexes.ASM_PEXTLW] = &_PEXTLW;
            ExecTable[OpIndexes.ASM_PEXTUB] = &_PEXTUB;
            ExecTable[OpIndexes.ASM_PEXTUH] = &_PEXTUH;
            ExecTable[OpIndexes.ASM_PEXTUW] = &_PEXTUW;
            ExecTable[OpIndexes.ASM_PHMADH] = &_PHMADH;
            ExecTable[OpIndexes.ASM_PHMSBH] = &_PHMSBH;
            ExecTable[OpIndexes.ASM_PINTEH] = &_PINTEH;
            ExecTable[OpIndexes.ASM_PINTH] = &_PINTH;
            ExecTable[OpIndexes.ASM_PLZCW] = &_PLZCW;
            ExecTable[OpIndexes.ASM_PMADDH] = &_PMADDH;
            ExecTable[OpIndexes.ASM_PMADDUW] = &_PMADDUW;
            ExecTable[OpIndexes.ASM_PMADDW] = &_PMADDW;
            ExecTable[OpIndexes.ASM_PMAXH] = &_PMAXH;
            ExecTable[OpIndexes.ASM_PMAXW] = &_PMAXW;
            ExecTable[OpIndexes.ASM_PMFHI] = &_PMFHI;
            ExecTable[OpIndexes.ASM_PMFHL_LH] = &_PMFHL_LH;
            ExecTable[OpIndexes.ASM_PMFHL_LW] = &_PMFHL_LW;
            ExecTable[OpIndexes.ASM_PMFHL_SH] = &_PMFHL_SH;
            ExecTable[OpIndexes.ASM_PMFHL_SLW] = &_PMFHL_SLW;
            ExecTable[OpIndexes.ASM_PMFHL_UW] = &_PMFHL_UW;
            ExecTable[OpIndexes.ASM_PMFLO] = &_PMFLO;
            ExecTable[OpIndexes.ASM_PMINH] = &_PMINH;
            ExecTable[OpIndexes.ASM_PMINW] = &_PMINW;
            ExecTable[OpIndexes.ASM_PMSUBH] = &_PMSUBH;
            ExecTable[OpIndexes.ASM_PMSUBW] = &_PMSUBW;
            ExecTable[OpIndexes.ASM_PMTHI] = &_PMTHI;
            ExecTable[OpIndexes.ASM_PMTHL_LW] = &_PMTHL_LW;
            ExecTable[OpIndexes.ASM_PMTLO] = &_PMTLO;
            ExecTable[OpIndexes.ASM_PMULTH] = &_PMULTH;
            ExecTable[OpIndexes.ASM_PMULTUW] = &_PMULTUW;
            ExecTable[OpIndexes.ASM_PMULTW] = &_PMULTW;
            ExecTable[OpIndexes.ASM_PNOR] = &_PNOR;
            ExecTable[OpIndexes.ASM_POR] = &_POR;
            ExecTable[OpIndexes.ASM_PPAC5] = &_PPAC5;
            ExecTable[OpIndexes.ASM_PPACB] = &_PPACB;
            ExecTable[OpIndexes.ASM_PPACH] = &_PPACH;
            ExecTable[OpIndexes.ASM_PPACW] = &_PPACW;
            ExecTable[OpIndexes.ASM_PREF] = &_PREF;
            ExecTable[OpIndexes.ASM_PREVH] = &_PREVH;
            ExecTable[OpIndexes.ASM_PROT3W] = &_PROT3W;
            ExecTable[OpIndexes.ASM_PSLLH] = &_PSLLH;
            ExecTable[OpIndexes.ASM_PSLLVW] = &_PSLLVW;
            ExecTable[OpIndexes.ASM_PSLLW] = &_PSLLW;
            ExecTable[OpIndexes.ASM_PSRAH] = &_PSRAH;
            ExecTable[OpIndexes.ASM_PSRAVW] = &_PSRAVW;
            ExecTable[OpIndexes.ASM_PSRAW] = &_PSRAW;
            ExecTable[OpIndexes.ASM_PSRLH] = &_PSRLH;
            ExecTable[OpIndexes.ASM_PSRLVW] = &_PSRLVW;
            ExecTable[OpIndexes.ASM_PSRLW] = &_PSRLW;
            ExecTable[OpIndexes.ASM_PSUBB] = &_PSUBB;
            ExecTable[OpIndexes.ASM_PSUBH] = &_PSUBH;
            ExecTable[OpIndexes.ASM_PSUBSB] = &_PSUBSB;
            ExecTable[OpIndexes.ASM_PSUBSH] = &_PSUBSH;
            ExecTable[OpIndexes.ASM_PSUBSW] = &_PSUBSW;
            ExecTable[OpIndexes.ASM_PSUBUB] = &_PSUBUB;
            ExecTable[OpIndexes.ASM_PSUBUH] = &_PSUBUH;
            ExecTable[OpIndexes.ASM_PSUBUW] = &_PSUBUW;
            ExecTable[OpIndexes.ASM_PSUBW] = &_PSUBW;
            ExecTable[OpIndexes.ASM_PXOR] = &_PXOR;
            ExecTable[OpIndexes.ASM_QFSRV] = &_QFSRV;
            ExecTable[OpIndexes.ASM_RSQRT_S] = &_RSQRT_S;
            ExecTable[OpIndexes.ASM_SB] = &_SB;
            ExecTable[OpIndexes.ASM_SD] = &_SD;
            ExecTable[OpIndexes.ASM_SDL] = &_SDL;
            ExecTable[OpIndexes.ASM_SDR] = &_SDR;
            ExecTable[OpIndexes.ASM_SH] = &_SH;
            ExecTable[OpIndexes.ASM_SLL] = &_SLL;
            ExecTable[OpIndexes.ASM_SLLV] = &_SLLV;
            ExecTable[OpIndexes.ASM_SLT] = &_SLT;
            ExecTable[OpIndexes.ASM_SLTI] = &_SLTI;
            ExecTable[OpIndexes.ASM_SLTIU] = &_SLTIU;
            ExecTable[OpIndexes.ASM_SLTU] = &_SLTU;
            ExecTable[OpIndexes.ASM_SQ] = &_SQ;
            ExecTable[OpIndexes.ASM_SQRT_S] = &_SQRT_S;
            ExecTable[OpIndexes.ASM_SRA] = &_SRA;
            ExecTable[OpIndexes.ASM_SRAV] = &_SRAV;
            ExecTable[OpIndexes.ASM_SRL] = &_SRL;
            ExecTable[OpIndexes.ASM_SRLV] = &_SRLV;
            ExecTable[OpIndexes.ASM_SUB] = &_SUB;
            ExecTable[OpIndexes.ASM_SUB_S] = &_SUB_S;
            ExecTable[OpIndexes.ASM_SUBA_S] = &_SUBA_S;
            ExecTable[OpIndexes.ASM_SUBU] = &_SUBU;
            ExecTable[OpIndexes.ASM_SW] = &_SW;
            ExecTable[OpIndexes.ASM_SWC1] = &_SWC1;
            ExecTable[OpIndexes.ASM_SWL] = &_SWL;
            ExecTable[OpIndexes.ASM_SWR] = &_SWR;
            ExecTable[OpIndexes.ASM_SYNC] = &_SYNC;
            ExecTable[OpIndexes.ASM_SYNC_P] = &_SYNC_P;
            ExecTable[OpIndexes.ASM_SYSCALL] = &_SYSCALL;
            ExecTable[OpIndexes.ASM_TEQ] = &_TEQ;
            ExecTable[OpIndexes.ASM_TEQI] = &_TEQI;
            ExecTable[OpIndexes.ASM_TGE] = &_TGE;
            ExecTable[OpIndexes.ASM_TGEI] = &_TGEI;
            ExecTable[OpIndexes.ASM_TGEIU] = &_TGEIU;
            ExecTable[OpIndexes.ASM_TGEU] = &_TGEU;
            ExecTable[OpIndexes.ASM_TLBP] = &_TLBP;
            ExecTable[OpIndexes.ASM_TLBR] = &_TLBR;
            ExecTable[OpIndexes.ASM_TLBWI] = &_TLBWI;
            ExecTable[OpIndexes.ASM_TLBWR] = &_TLBWR;
            ExecTable[OpIndexes.ASM_TLT] = &_TLT;
            ExecTable[OpIndexes.ASM_TLTI] = &_TLTI;
            ExecTable[OpIndexes.ASM_TLTIU] = &_TLTIU;
            ExecTable[OpIndexes.ASM_TLTU] = &_TLTU;
            ExecTable[OpIndexes.ASM_TNE] = &_TNE;
            ExecTable[OpIndexes.ASM_TNEI] = &_TNEI;
            ExecTable[OpIndexes.ASM_XOR] = &_XOR;
            ExecTable[OpIndexes.ASM_XORI] = &_XORI;

        }
        */
    }
}
