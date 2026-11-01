using System;
using System.Collections.Generic;
using System.Text;

namespace PX86
{
    public static partial class MicroUpperAsm
    {
        public static class OpIndexes
        {
            public const int ASM_UPPER_ABS = 0; public const int ASM_UPPER_ADD = 1; public const int ASM_UPPER_ADDA = 2; public const int ASM_UPPER_ADDAi = 3; public const int ASM_UPPER_ADDAq = 4; public const int ASM_UPPER_ADDAw = 5;
            public const int ASM_UPPER_ADDAx = 6; public const int ASM_UPPER_ADDAy = 7; public const int ASM_UPPER_ADDAz = 8; public const int ASM_UPPER_ADDi = 9; public const int ASM_UPPER_ADDq = 10;
            public const int ASM_UPPER_ADDw = 11; public const int ASM_UPPER_ADDx = 12; public const int ASM_UPPER_ADDy = 13; public const int ASM_UPPER_ADDz = 14; public const int ASM_UPPER_CLIP = 15;
            public const int ASM_UPPER_FTOI0 = 16; public const int ASM_UPPER_FTOI12 = 17; public const int ASM_UPPER_FTOI15 = 18; public const int ASM_UPPER_FTOI4 = 19; public const int ASM_UPPER_ITOF0 = 20;
            public const int ASM_UPPER_ITOF12 = 21; public const int ASM_UPPER_ITOF15 = 22; public const int ASM_UPPER_ITOF4 = 23; public const int ASM_UPPER_MADD = 24; public const int ASM_UPPER_MADDA = 25;
            public const int ASM_UPPER_MADDAi = 26; public const int ASM_UPPER_MADDAq = 27; public const int ASM_UPPER_MADDAw = 28; public const int ASM_UPPER_MADDAx = 29; public const int ASM_UPPER_MADDAy = 30;
            public const int ASM_UPPER_MADDAz = 31; public const int ASM_UPPER_MADDi = 32; public const int ASM_UPPER_MADDq = 33; public const int ASM_UPPER_MADDw = 34; public const int ASM_UPPER_MADDx = 35;
            public const int ASM_UPPER_MADDy = 36; public const int ASM_UPPER_MADDz = 37; public const int ASM_UPPER_MAX = 38; public const int ASM_UPPER_MAXi = 39; public const int ASM_UPPER_MAXw = 40;
            public const int ASM_UPPER_MAXx = 41; public const int ASM_UPPER_MAXy = 42; public const int ASM_UPPER_MAXz = 43; public const int ASM_UPPER_MINI = 44; public const int ASM_UPPER_MINIi = 45;
            public const int ASM_UPPER_MINIw = 46; public const int ASM_UPPER_MINIx = 47; public const int ASM_UPPER_MINIy = 48; public const int ASM_UPPER_MINIz = 49; public const int ASM_UPPER_MSUB = 50;
            public const int ASM_UPPER_MSUBA = 51; public const int ASM_UPPER_MSUBAi = 52; public const int ASM_UPPER_MSUBAq = 53; public const int ASM_UPPER_MSUBAw = 54; public const int ASM_UPPER_MSUBAx = 55;
            public const int ASM_UPPER_MSUBAy = 56; public const int ASM_UPPER_MSUBAz = 57; public const int ASM_UPPER_MSUBi = 58; public const int ASM_UPPER_MSUBq = 59; public const int ASM_UPPER_MSUBw = 60;
            public const int ASM_UPPER_MSUBx = 61; public const int ASM_UPPER_MSUBy = 62; public const int ASM_UPPER_MSUBz = 63; public const int ASM_UPPER_MUL = 64; public const int ASM_UPPER_MULA = 65;
            public const int ASM_UPPER_MULAi = 66; public const int ASM_UPPER_MULAq = 67; public const int ASM_UPPER_MULAw = 68; public const int ASM_UPPER_MULAx = 69; public const int ASM_UPPER_MULAy = 70;
            public const int ASM_UPPER_MULAz = 71; public const int ASM_UPPER_MULi = 72; public const int ASM_UPPER_MULq = 73; public const int ASM_UPPER_MULw = 74; public const int ASM_UPPER_MULx = 75;
            public const int ASM_UPPER_MULy = 76; public const int ASM_UPPER_MULz = 77; public const int ASM_UPPER_NOP = 78; public const int ASM_UPPER_OPMSUB = 79; public const int ASM_UPPER_OPMULA = 80;
            public const int ASM_UPPER_SUB = 81; public const int ASM_UPPER_SUBA = 82; public const int ASM_UPPER_SUBAi = 83; public const int ASM_UPPER_SUBAq = 84; public const int ASM_UPPER_SUBAw = 85;
            public const int ASM_UPPER_SUBAx = 86; public const int ASM_UPPER_SUBAy = 87; public const int ASM_UPPER_SUBAz = 88; public const int ASM_UPPER_SUBi = 89; public const int ASM_UPPER_SUBq = 90;
            public const int ASM_UPPER_SUBw = 91; public const int ASM_UPPER_SUBx = 92; public const int ASM_UPPER_SUBy = 93; public const int ASM_UPPER_SUBz = 94; public static readonly string[] Instr = {
                "ABS", "ADD", "ADDA", "ADDAi", "ADDAq", "ADDAw", "ADDAx", "ADDAy", "ADDAz", "ADDi", "ADDq", "ADDw", "ADDx", "ADDy", "ADDz", "CLIP", "FTOI0", "FTOI12", "FTOI15", "FTOI4", "ITOF0",
                "ITOF12", "ITOF15", "ITOF4", "MADD", "MADDA", "MADDAi", "MADDAq", "MADDAw", "MADDAx", "MADDAy", "MADDAz", "MADDi", "MADDq", "MADDw", "MADDx", "MADDy", "MADDz", "MAX", "MAXi", "MAXw",
                "MAXx", "MAXy", "MAXz", "MINI", "MINIi", "MINIw", "MINIx", "MINIy", "MINIz", "MSUB", "MSUBA", "MSUBAi", "MSUBAq", "MSUBAw", "MSUBAx", "MSUBAy", "MSUBAz", "MSUBi", "MSUBq", "MSUBw",
                "MSUBx", "MSUBy", "MSUBz", "MUL", "MULA", "MULAi", "MULAq", "MULAw", "MULAx", "MULAy", "MULAz", "MULi", "MULq", "MULw", "MULx", "MULy", "MULz", "NOP", "OPMSUB", "OPMULA",
                "SUB", "SUBA", "SUBAi", "SUBAq", "SUBAw", "SUBAx", "SUBAy", "SUBAz", "SUBi", "SUBq", "SUBw", "SUBx", "SUBy", "SUBz" };
        }
    }
}