using System;
using System.Collections.Generic;
using System.Text;

namespace PX86
{
    public static partial class MicroLowerAsm
    {
        public static class OpIndexes
        {
            public const int ASM_LOWER_B = 0; public const int ASM_LOWER_BAL = 1; public const int ASM_LOWER_DIV = 2; public const int ASM_LOWER_EATAN = 3; public const int ASM_LOWER_EATANxy = 4; public const int ASM_LOWER_EATANxz = 5;
            public const int ASM_LOWER_EEXP = 6; public const int ASM_LOWER_ELENG = 7; public const int ASM_LOWER_ERCPR = 8; public const int ASM_LOWER_ERLENG = 9; public const int ASM_LOWER_ERSADD = 10;
            public const int ASM_LOWER_ERSQRT = 11; public const int ASM_LOWER_ESADD = 12; public const int ASM_LOWER_ESIN = 13; public const int ASM_LOWER_ESQRT = 14; public const int ASM_LOWER_ESUM = 15;
            public const int ASM_LOWER_FCAND = 16; public const int ASM_LOWER_FCEQ = 17; public const int ASM_LOWER_FCGET = 18; public const int ASM_LOWER_FCOR = 19; public const int ASM_LOWER_FCSET = 20;
            public const int ASM_LOWER_FMAND = 21; public const int ASM_LOWER_FMEQ = 22; public const int ASM_LOWER_FMOR = 23; public const int ASM_LOWER_FSAND = 24; public const int ASM_LOWER_FSEQ = 25;
            public const int ASM_LOWER_FSOR = 26; public const int ASM_LOWER_FSSET = 27; public const int ASM_LOWER_IADD = 28; public const int ASM_LOWER_IADDI = 29; public const int ASM_LOWER_IADDIU = 30;
            public const int ASM_LOWER_IAND = 31; public const int ASM_LOWER_IBEQ = 32; public const int ASM_LOWER_IBGEZ = 33; public const int ASM_LOWER_IBGTZ = 34; public const int ASM_LOWER_IBLEZ = 35;
            public const int ASM_LOWER_IBLTZ = 36; public const int ASM_LOWER_IBNE = 37; public const int ASM_LOWER_ILW = 38; public const int ASM_LOWER_ILWR = 39; public const int ASM_LOWER_IOR = 40;
            public const int ASM_LOWER_ISUB = 41; public const int ASM_LOWER_ISUBIU = 42; public const int ASM_LOWER_ISW = 43; public const int ASM_LOWER_ISWR = 44; public const int ASM_LOWER_JALR = 45;
            public const int ASM_LOWER_JR = 46; public const int ASM_LOWER_LQ = 47; public const int ASM_LOWER_LQD = 48; public const int ASM_LOWER_LQI = 49; public const int ASM_LOWER_MFIR = 50;
            public const int ASM_LOWER_MFP = 51; public const int ASM_LOWER_MOVE = 52; public const int ASM_LOWER_MR32 = 53; public const int ASM_LOWER_MTIR = 54; public const int ASM_LOWER_RGET = 55;
            public const int ASM_LOWER_RINIT = 56; public const int ASM_LOWER_RNEXT = 57; public const int ASM_LOWER_RSQRT = 58; public const int ASM_LOWER_RXOR = 59; public const int ASM_LOWER_SQ = 60;
            public const int ASM_LOWER_SQD = 61; public const int ASM_LOWER_SQI = 62; public const int ASM_LOWER_SQRT = 63; public const int ASM_LOWER_WAITP = 64; public const int ASM_LOWER_WAITQ = 65;
            public const int ASM_LOWER_XGKICK = 66; public const int ASM_LOWER_XITOP = 67; public const int ASM_LOWER_XTOP = 68; public static readonly string[] Instr = {
            "B", "BAL", "DIV", "EATAN", "EATANxy", "EATANxz", "EEXP", "ELENG", "ERCPR", "ERLENG", "ERSADD", "ERSQRT", "ESADD", "ESIN", "ESQRT", "ESUM", "FCAND", "FCEQ", "FCGET", "FCOR", "FCSET",
            "FMAND", "FMEQ", "FMOR", "FSAND", "FSEQ", "FSOR", "FSSET", "IADD", "IADDI", "IADDIU", "IAND", "IBEQ", "IBGEZ", "IBGTZ", "IBLEZ", "IBLTZ", "IBNE", "ILW", "ILWR", "IOR",
            "ISUB", "ISUBIU", "ISW", "ISWR", "JALR", "JR", "LQ", "LQD", "LQI", "MFIR", "MFP", "MOVE", "MR32", "MTIR", "RGET", "RINIT", "RNEXT", "RSQRT", "RXOR", "SQ",
            "SQD", "SQI", "SQRT", "WAITP", "WAITQ", "XGKICK", "XITOP", "XTOP" };
        }
    }
}