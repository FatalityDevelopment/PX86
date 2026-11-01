namespace PX86
{
    public static unsafe partial class Gekko
    {
        public static class OpIndexes
        {
            public const int ASM_ADD = 0; public const int ASM_ADDC = 1; public const int ASM_ADDE = 2;
            public const int ASM_ADDI = 3; public const int ASM_ADDIC = 4; public const int ASM_ADDIC_ = 5;
            public const int ASM_ADDIS = 6; public const int ASM_ADDZE = 7; public const int ASM_AND = 8;
            public const int ASM_ANDC = 9; public const int ASM_ANDI_ = 10; public const int ASM_ANDIS_ = 11;
            public const int ASM_B = 12; public const int ASM_BC = 13; public const int ASM_BCCTR = 14;
            public const int ASM_BCLR = 15; public const int ASM_CMP = 16; public const int ASM_CMPI = 17;
            public const int ASM_CMPL = 18; public const int ASM_CMPLI = 19; public const int ASM_CNTLZW = 20;
            public const int ASM_CRAND = 21; public const int ASM_CRANDC = 22; public const int ASM_CREQV = 23;
            public const int ASM_CRNAND = 24; public const int ASM_CRNOR = 25; public const int ASM_CROR = 26;
            public const int ASM_CRORC = 27; public const int ASM_CRXOR = 28; public const int ASM_DCBF = 29;
            public const int ASM_DCBI = 30; public const int ASM_DCBST = 31; public const int ASM_DCBT = 32;
            public const int ASM_DCBTST = 33; public const int ASM_DCBZ = 34; public const int ASM_DIVW = 35;
            public const int ASM_DIVWU = 36; public const int ASM_EQV = 37; public const int ASM_EXTSB = 38;
            public const int ASM_EXTSH = 39; public const int ASM_FABS = 40; public const int ASM_FADD = 41;
            public const int ASM_FADDS = 42; public const int ASM_FCMPO = 43; public const int ASM_FCMPU = 44;
            public const int ASM_FCTIW = 45; public const int ASM_FCTIWZ = 46; public const int ASM_FDIV = 47;
            public const int ASM_FDIVS = 48; public const int ASM_FMADD = 49; public const int ASM_FMADDS = 50;
            public const int ASM_FMR = 51; public const int ASM_FMSUB = 52; public const int ASM_FMSUBS = 53;
            public const int ASM_FMUL = 54; public const int ASM_FMULS = 55; public const int ASM_FNABS = 56;
            public const int ASM_FNEG = 57; public const int ASM_FNMADD = 58; public const int ASM_FNMADDS = 59;
            public const int ASM_FNMSUB = 60; public const int ASM_FNMSUBS = 61; public const int ASM_FRES = 62;
            public const int ASM_FRSP = 63; public const int ASM_FRSQRTE = 64; public const int ASM_FSEL = 65;
            public const int ASM_FSQRT = 66; public const int ASM_FSQRTS = 67; public const int ASM_FSUB = 68;
            public const int ASM_FSUBS = 69; public const int ASM_ICBI = 70; public const int ASM_ISYNC = 71;
            public const int ASM_LBZ = 72; public const int ASM_LBZU = 73; public const int ASM_LBZUX = 74;
            public const int ASM_LBZX = 75; public const int ASM_LFD = 76; public const int ASM_LFDU = 77;
            public const int ASM_LFDUX = 78; public const int ASM_LFDX = 79; public const int ASM_LFS = 80;
            public const int ASM_LFSU = 81; public const int ASM_LFSUX = 82; public const int ASM_LFSX = 83;
            public const int ASM_LHA = 84; public const int ASM_LHAU = 85; public const int ASM_LHAX = 86;
            public const int ASM_LHBRX = 87; public const int ASM_LHZ = 88; public const int ASM_LHZU = 89;
            public const int ASM_LHZUX = 90; public const int ASM_LHZX = 91; public const int ASM_LMW = 92;
            public const int ASM_LSWI = 93; public const int ASM_LSWX = 94; public const int ASM_LWARX = 95;
            public const int ASM_LWBRX = 96; public const int ASM_LWZ = 97; public const int ASM_LWZU = 98;
            public const int ASM_LWZUX = 99; public const int ASM_LWZX = 100; public const int ASM_MCRF = 101;
            public const int ASM_MCRFS = 102; public const int ASM_MFCR = 103; public const int ASM_MFFS = 104;
            public const int ASM_MFMSR = 105; public const int ASM_MFSPR = 106; public const int ASM_MTCRF = 107;
            public const int ASM_MTFSB0 = 108; public const int ASM_MTFSB1 = 109; public const int ASM_MTFSF = 110;
            public const int ASM_MTFSFI = 111; public const int ASM_MTMSR = 112; public const int ASM_MTSPR = 113;
            public const int ASM_MTSR = 114; public const int ASM_MTSRIN = 115; public const int ASM_MULHW = 116;
            public const int ASM_MULHWU = 117; public const int ASM_MULLI = 118; public const int ASM_MULLW = 119;
            public const int ASM_NAND = 120; public const int ASM_NEG = 121; public const int ASM_NOR = 122;
            public const int ASM_OR = 123; public const int ASM_ORC = 124; public const int ASM_ORI = 125;
            public const int ASM_ORIS = 126; public const int ASM_PSQ_L = 127; public const int ASM_PSQ_LU = 128;
            public const int ASM_PSQ_LUX = 129; public const int ASM_PSQ_LX = 130; public const int ASM_PSQ_ST = 131;
            public const int ASM_PSQ_STU = 132; public const int ASM_PSQ_STUX = 133; public const int ASM_PSQ_STX = 134;
            public const int ASM_PS_ABS = 135; public const int ASM_PS_ADD = 136; public const int ASM_PS_CMPO0 = 137;
            public const int ASM_PS_CMPO1 = 138; public const int ASM_PS_CMPU0 = 139; public const int ASM_PS_CMPU1 = 140;
            public const int ASM_PS_DIV = 141; public const int ASM_PS_MADD = 142; public const int ASM_PS_MADDS0 = 143;
            public const int ASM_PS_MADDS1 = 144; public const int ASM_PS_MERGE00 = 145; public const int ASM_PS_MERGE01 = 146;
            public const int ASM_PS_MERGE10 = 147; public const int ASM_PS_MERGE11 = 148; public const int ASM_PS_MR = 149;
            public const int ASM_PS_MSUB = 150; public const int ASM_PS_MUL = 151; public const int ASM_PS_MULS0 = 152;
            public const int ASM_PS_MULS1 = 153; public const int ASM_PS_NABS = 154; public const int ASM_PS_NEG = 155;
            public const int ASM_PS_NMADD = 156; public const int ASM_PS_NMSUB = 157; public const int ASM_PS_RES = 158;
            public const int ASM_PS_RSQRTE = 159; public const int ASM_PS_SEL = 160; public const int ASM_PS_SUB = 161;
            public const int ASM_PS_SUM0 = 162; public const int ASM_PS_SUM1 = 163; public const int ASM_RFI = 164;
            public const int ASM_RLWIMI = 165; public const int ASM_RLWINM = 166; public const int ASM_RLWNM = 167;
            public const int ASM_SC = 168; public const int ASM_SLW = 169; public const int ASM_SRAW = 170;
            public const int ASM_SRAWI = 171; public const int ASM_SRW = 172; public const int ASM_STB = 173;
            public const int ASM_STBU = 174; public const int ASM_STBUX = 175; public const int ASM_STBX = 176;
            public const int ASM_STFD = 177; public const int ASM_STFDU = 178; public const int ASM_STFDUX = 179;
            public const int ASM_STFDX = 180; public const int ASM_STFIWX = 181; public const int ASM_STFS = 182;
            public const int ASM_STFSU = 183; public const int ASM_STFSUX = 184; public const int ASM_STFSX = 185;
            public const int ASM_STH = 186; public const int ASM_STHBRX = 187; public const int ASM_STHU = 188;
            public const int ASM_STHX = 189; public const int ASM_STMW = 190; public const int ASM_STSWI = 191;
            public const int ASM_STSWX = 192; public const int ASM_STW = 193; public const int ASM_STWBRX = 194;
            public const int ASM_STWCX_ = 195; public const int ASM_STWU = 196; public const int ASM_STWUX = 197;
            public const int ASM_STWX = 198; public const int ASM_SUBF = 199; public const int ASM_SUBFC = 200;
            public const int ASM_SUBFE = 201; public const int ASM_SUBFIC = 202; public const int ASM_SUBFME = 203;
            public const int ASM_SUBFZE = 204; public const int ASM_SYNC = 205; public const int ASM_TW = 206;
            public const int ASM_TWI = 207; public const int ASM_XOR = 208; public const int ASM_XORI = 209;
            public const int ASM_XORIS = 210;
        }
    }
}
