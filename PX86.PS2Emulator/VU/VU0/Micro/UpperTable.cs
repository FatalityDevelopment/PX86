using OpIndexes = global::PX86.MicroUpperAsm.OpIndexes;
using MicroUpperAsm = global::PX86.MicroUpperAsm;
using PX86.PS2Emulator.Memory;
using PX86;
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

namespace PX86.PS2Emulator.VU.VU0
{
    public unsafe partial class VU0
    {
        public readonly unsafe delegate*<VU0, ref VU_ICacheEntry, void>[] MicroUpperTable = new delegate*<VU0, ref VU_ICacheEntry, void>[]
        {
            &UPPER_ABS, &UPPER_ADD, &UPPER_ADDA, &UPPER_ADDAi, &UPPER_ADDAq, &UPPER_ADDAw,
            &UPPER_ADDAx, &UPPER_ADDAy, &UPPER_ADDAz, &UPPER_ADDi, &UPPER_ADDq,
            &UPPER_ADDw, &UPPER_ADDx, &UPPER_ADDy, &UPPER_ADDz, &UPPER_CLIP,
            &UPPER_FTOI0, &UPPER_FTOI12, &UPPER_FTOI15, &UPPER_FTOI4, &UPPER_ITOF0,
            &UPPER_ITOF12, &UPPER_ITOF15, &UPPER_ITOF4, &UPPER_MADD, &UPPER_MADDA,
            &UPPER_MADDAi, &UPPER_MADDAq, &UPPER_MADDAw, &UPPER_MADDAx, &UPPER_MADDAy,
            &UPPER_MADDAz, &UPPER_MADDi, &UPPER_MADDq, &UPPER_MADDw, &UPPER_MADDx,
            &UPPER_MADDy, &UPPER_MADDz, &UPPER_MAX, &UPPER_MAXi, &UPPER_MAXw,
            &UPPER_MAXx, &UPPER_MAXy, &UPPER_MAXz, &UPPER_MINI, &UPPER_MINIi,
            &UPPER_MINIw, &UPPER_MINIx, &UPPER_MINIy, &UPPER_MINIz, &UPPER_MSUB,
            &UPPER_MSUBA, &UPPER_MSUBAi, &UPPER_MSUBAq, &UPPER_MSUBAw, &UPPER_MSUBAx,
            &UPPER_MSUBAy, &UPPER_MSUBAz, &UPPER_MSUBi, &UPPER_MSUBq, &UPPER_MSUBw,
            &UPPER_MSUBx, &UPPER_MSUBy, &UPPER_MSUBz, &UPPER_MUL, &UPPER_MULA,
            &UPPER_MULAi, &UPPER_MULAq, &UPPER_MULAw, &UPPER_MULAx, &UPPER_MULAy,
            &UPPER_MULAz, &UPPER_MULi, &UPPER_MULq, &UPPER_MULw, &UPPER_MULx,
            &UPPER_MULy, &UPPER_MULz, &UPPER_NOP, &UPPER_OPMSUB, &UPPER_OPMULA,
            &UPPER_SUB, &UPPER_SUBA, &UPPER_SUBAi, &UPPER_SUBAq, &UPPER_SUBAw,
            &UPPER_SUBAx, &UPPER_SUBAy, &UPPER_SUBAz, &UPPER_SUBi, &UPPER_SUBq,
            &UPPER_SUBw, &UPPER_SUBx, &UPPER_SUBy, &UPPER_SUBz
        };



    }
}
