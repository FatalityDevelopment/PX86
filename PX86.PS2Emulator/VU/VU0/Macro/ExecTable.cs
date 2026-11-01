using OpIndexes = global::PX86.OpIndexes;
using MacroAsm = global::PX86.MacroAsm;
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
        public readonly unsafe delegate*<EE.EE, VU0, ref R5900.ICacheEntry, int>[] MacroTable = new delegate*<EE.EE, VU0, ref R5900.ICacheEntry, int>[]
        {
            &MACRO_BC2F, &MACRO_BC2FL, &MACRO_BC2T, &MACRO_BC2TL, &MACRO_CFC2, &MACRO_CTC2,
            &MACRO_LQC2, &MACRO_QMFC2, &MACRO_QMTC2, &MACRO_SQC2, &MACRO_VABS, &MACRO_VADD,
            &MACRO_VADDA, &MACRO_VADDAi, &MACRO_VADDAq, &MACRO_VADDAw, &MACRO_VADDAx, &MACRO_VADDAy,
            &MACRO_VADDAz, &MACRO_VADDi, &MACRO_VADDq, &MACRO_VADDw, &MACRO_VADDx, &MACRO_VADDy,
            &MACRO_VADDz, &MACRO_VCALLMS, &MACRO_VCALLMSR, &MACRO_VCLIP, &MACRO_VDIV, &MACRO_VFTOI0,
            &MACRO_VFTOI12, &MACRO_VFTOI15, &MACRO_VFTOI4, &MACRO_VIADD, &MACRO_VIADDI, &MACRO_VIAND,
            &MACRO_VILWR, &MACRO_VIOR, &MACRO_VISUB, &MACRO_VISWR, &MACRO_VITOF0, &MACRO_VITOF12,
            &MACRO_VITOF15, &MACRO_VITOF4, &MACRO_VLQD, &MACRO_VLQI, &MACRO_VMADD, &MACRO_VMADDA,
            &MACRO_VMADDAi, &MACRO_VMADDAq, &MACRO_VMADDAw, &MACRO_VMADDAx, &MACRO_VMADDAy, &MACRO_VMADDAz,
            &MACRO_VMADDi, &MACRO_VMADDq, &MACRO_VMADDw, &MACRO_VMADDx, &MACRO_VMADDy, &MACRO_VMADDz,
            &MACRO_VMAX, &MACRO_VMAXi, &MACRO_VMAXw, &MACRO_VMAXx, &MACRO_VMAXy, &MACRO_VMAXz,
            &MACRO_VMFIR, &MACRO_VMINI, &MACRO_VMINIi, &MACRO_VMINIw, &MACRO_VMINIx, &MACRO_VMINIy,
            &MACRO_VMINIz, &MACRO_VMOVE, &MACRO_VMR32, &MACRO_VMSUB, &MACRO_VMSUBA, &MACRO_VMSUBAi,
            &MACRO_VMSUBAq, &MACRO_VMSUBAw, &MACRO_VMSUBAx, &MACRO_VMSUBAy, &MACRO_VMSUBAz, &MACRO_VMSUBi,
            &MACRO_VMSUBq, &MACRO_VMSUBw, &MACRO_VMSUBx, &MACRO_VMSUBy, &MACRO_VMSUBz, &MACRO_VMTIR,
            &MACRO_VMUL, &MACRO_VMULA, &MACRO_VMULAi, &MACRO_VMULAq, &MACRO_VMULAw, &MACRO_VMULAx,
            &MACRO_VMULAy, &MACRO_VMULAz, &MACRO_VMULi, &MACRO_VMULq, &MACRO_VMULw, &MACRO_VMULx,
            &MACRO_VMULy, &MACRO_VMULz, &MACRO_VNOP, &MACRO_VOPMSUB, &MACRO_VOPMULA, &MACRO_VRGET,
            &MACRO_VRINIT, &MACRO_VRNEXT, &MACRO_VRSQRT, &MACRO_VRXOR, &MACRO_VSQD, &MACRO_VSQI,
            &MACRO_VSQRT, &MACRO_VSUB, &MACRO_VSUBA, &MACRO_VSUBAi, &MACRO_VSUBAq, &MACRO_VSUBAw,
            &MACRO_VSUBAx, &MACRO_VSUBAy, &MACRO_VSUBAz, &MACRO_VSUBi, &MACRO_VSUBq, &MACRO_VSUBw,
            &MACRO_VSUBx, &MACRO_VSUBy, &MACRO_VSUBz, &MACRO_VWAITQ
        };


    }
}
