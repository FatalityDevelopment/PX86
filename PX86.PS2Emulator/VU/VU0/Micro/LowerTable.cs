using OpIndexes = global::PX86.MicroLowerAsm.OpIndexes;
using MicroLowerAsm = global::PX86.MicroLowerAsm;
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
        //public delegate*<VU0, ref VU_MicroLower_AsmStructure, int>[] MicroLowerTable = null!;
        //public delegate*<VU0, ref VU_ICacheEntry, void>[] MicroLowerTable = null!;
        public readonly unsafe delegate*<VU0, ref VU_ICacheEntry, void>[] MicroLowerTable = new delegate*<VU0, ref VU_ICacheEntry, void>[]
        {
            &LOWER_B, &LOWER_BAL, &LOWER_DIV, &LOWER_EATAN, &LOWER_EATANxy, &LOWER_EATANxz,
            &LOWER_EEXP, &LOWER_ELENG, &LOWER_ERCPR, &LOWER_ERLENG, &LOWER_ERSADD,
            &LOWER_ERSQRT, &LOWER_ESADD, &LOWER_ESIN, &LOWER_ESQRT, &LOWER_ESUM,
            &LOWER_FCAND, &LOWER_FCEQ, &LOWER_FCGET, &LOWER_FCOR, &LOWER_FCSET,
            &LOWER_FMAND, &LOWER_FMEQ, &LOWER_FMOR, &LOWER_FSAND, &LOWER_FSEQ,
            &LOWER_FSOR, &LOWER_FSSET, &LOWER_IADD, &LOWER_IADDI, &LOWER_IADDIU,
            &LOWER_IAND, &LOWER_IBEQ, &LOWER_IBGEZ, &LOWER_IBGTZ, &LOWER_IBLEZ,
            &LOWER_IBLTZ, &LOWER_IBNE, &LOWER_ILW, &LOWER_ILWR, &LOWER_IOR,
            &LOWER_ISUB, &LOWER_ISUBIU, &LOWER_ISW, &LOWER_ISWR, &LOWER_JALR,
            &LOWER_JR, &LOWER_LQ, &LOWER_LQD, &LOWER_LQI, &LOWER_MFIR,
            &LOWER_MFP, &LOWER_MOVE, &LOWER_MR32, &LOWER_MTIR, &LOWER_RGET,
            &LOWER_RINIT, &LOWER_RNEXT, &LOWER_RSQRT, &LOWER_RXOR, &LOWER_SQ,
            &LOWER_SQD, &LOWER_SQI, &LOWER_SQRT, &LOWER_WAITP, &LOWER_WAITQ,
            &LOWER_XGKICK, &LOWER_XITOP, &LOWER_XTOP
        };



    }
}