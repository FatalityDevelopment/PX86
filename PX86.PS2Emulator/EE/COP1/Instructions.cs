using PX86;
using System.Collections.Generic;
using System.Linq;
using System;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace PX86.PS2Emulator.EE
{
    public unsafe partial class EE
    {
        private const uint FpuFlagC = 0x00800000u;
        private const uint FpuFlagI = 0x00020000u;
        private const uint FpuFlagD = 0x00010000u;
        private const uint FpuFlagO = 0x00008000u;
        private const uint FpuFlagU = 0x00004000u;
        private const uint FpuFlagSI = 0x00000040u;
        private const uint FpuFlagSD = 0x00000020u;
        private const uint FpuFlagSO = 0x00000010u;
        private const uint FpuFlagSU = 0x00000008u;
        private const uint PosInfinity = 0x7F800000u;
        private const uint PosFmax = 0x7F7FFFFFu;

        private static float FpuDouble(uint bits)
        {
            switch (bits & 0x7F800000u)
            {
                case 0:
                    bits &= 0x80000000u;
                    break;
                case PosInfinity:
                    bits = (bits & 0x80000000u) | PosFmax;
                    break;
            }

            return BitConverter.Int32BitsToSingle(unchecked((int)bits));
        }

        // DIV.S and SQRT.S round to nearest; every other FPU op chops, and the host thread
        // runs with chop. The chopped single is the one at or below the exact magnitude;
        // comparing the exact value with the halfway point to the next single (all exact in
        // double: 25x24 / 25x25-bit products) decides whether nearest rounds it up.
        private static float DivNearest(float a, float b)
        {
            float f = a / b;
            uint bits = unchecked((uint)BitConverter.SingleToInt32Bits(f));
            uint exp = bits & 0x7F800000u;
            if (exp == 0 || exp == 0x7F800000u)
                return f;
            float next = BitConverter.Int32BitsToSingle(unchecked((int)(bits + 1)));
            if ((unchecked((uint)BitConverter.SingleToInt32Bits(next)) & 0x7F800000u) == 0x7F800000u)
                return f;
            double mid = Math.Abs(((double)f + next) * 0.5);
            double exact = Math.Abs((double)a);
            double half = mid * Math.Abs((double)b);
            return exact > half || (exact == half && (bits & 1u) != 0) ? next : f;
        }

        private static float SqrtNearest(float a)
        {
            float f = (float)Math.Sqrt(a);
            uint bits = unchecked((uint)BitConverter.SingleToInt32Bits(f));
            uint exp = bits & 0x7F800000u;
            if (exp == 0 || exp == 0x7F800000u)
                return f;
            float next = BitConverter.Int32BitsToSingle(unchecked((int)(bits + 1)));
            double mid = ((double)f + next) * 0.5;
            double half = mid * mid;
            return a > half || (a == half && (bits & 1u) != 0) ? next : f;
        }

        private static void SetFpuFloat(ref RegisterFloat reg, float value)
        {
            reg.u32 = unchecked((uint)BitConverter.SingleToInt32Bits(value));
        }

        private static bool CheckOverflow(EE cpu, ref RegisterFloat reg, uint flags)
        {
            if ((reg.u32 & ~0x80000000u) != PosInfinity)
            {
                if ((flags & FpuFlagO) != 0) cpu.FCr[31].u32 &= ~FpuFlagO;
                return false;
            }

            reg.u32 = (reg.u32 & 0x80000000u) | PosFmax;
            cpu.FCr[31].u32 |= flags;
            return true;
        }

        private static bool CheckUnderflow(EE cpu, ref RegisterFloat reg, uint flags)
        {
            if ((reg.u32 & 0x7F800000u) != 0 || (reg.u32 & 0x007FFFFFu) == 0)
            {
                if ((flags & FpuFlagU) != 0) cpu.FCr[31].u32 &= ~FpuFlagU;
                return false;
            }

            reg.u32 &= 0x80000000u;
            cpu.FCr[31].u32 |= flags;
            return true;
        }

        private static void NormalizeFpuResult(EE cpu, ref RegisterFloat reg, uint overflowFlags, uint underflowFlags)
        {
            if (CheckOverflow(cpu, ref reg, overflowFlags))
                return;
            CheckUnderflow(cpu, ref reg, underflowFlags);
        }

        private static void FpuAdd(EE cpu, ref RegisterFloat dst, uint fs, uint ft, uint overflowFlags, uint underflowFlags)
        {
            SetFpuFloat(ref dst, FpuDouble(fs) + FpuDouble(ft));
            NormalizeFpuResult(cpu, ref dst, overflowFlags, underflowFlags);
        }

        private static void FpuSub(EE cpu, ref RegisterFloat dst, uint fs, uint ft, uint overflowFlags, uint underflowFlags)
        {
            SetFpuFloat(ref dst, FpuDouble(fs) - FpuDouble(ft));
            NormalizeFpuResult(cpu, ref dst, overflowFlags, underflowFlags);
        }

        private static void FpuMul(EE cpu, ref RegisterFloat dst, uint fs, uint ft, uint overflowFlags, uint underflowFlags)
        {
            SetFpuFloat(ref dst, FpuDouble(fs) * FpuDouble(ft));
            NormalizeFpuResult(cpu, ref dst, overflowFlags, underflowFlags);
        }


        //==================================================================== COP1
        public static int _LWC1(EE cpu, ref R5900.ICacheEntry op){
            // lwc1 ft, %i(base)
            // 3-> base, ft, %i,

            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32_1 + op.Imm;

            return cpu.tlb.TLB_Read_COP1(cpu, (uint)cpu.runState->LoadStoreAddress, op.Ft);
        }

        public static int _SWC1(EE cpu, ref R5900.ICacheEntry op){
            // swc1 ft, %i(base)
            // 3-> base, ft, %i,

            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32_1 + op.Imm;

            return cpu.tlb.TLB_Write_COP1(cpu, (uint)cpu.runState->LoadStoreAddress, op.Ft);
        }

        public static int _MFC1(EE cpu, ref R5900.ICacheEntry op){
            //mfc1 rt, fs
            //2-> rt, fs
            int rt = op.Rt;
            int fs = op.Fs;

            if (rt == 0)
                return 0;

            cpu.GPr[rt].s64_1 = cpu.FPr[fs].s32;

            return 0;
        }
        public static int _MTC1(EE cpu, ref R5900.ICacheEntry op){
            //mtc1 rt, fs
            //2-> rt, fs

            cpu.FPr[op.Fs].u32 = cpu.GPr[op.Rt].u32_1;

            return 0;
        } //----------mtc1
        public static int _BC1F(EE cpu, ref R5900.ICacheEntry op){
            //bc1f %i
            //1-> %i, 
            if ((cpu.FCr[31].u32 & 0x800000) == 0)
            {
                cpu.runState->isBranching = 1;
                cpu.runState->GlobalNewIndex = op.bTarget; // cpu.runState->GlobalIndex + op.Imm + 1;
            }
            return 0;
        } //----------bc1f

        public static int _BC1FL(EE cpu, ref R5900.ICacheEntry op){
            //bc1fl %i
            //1-> %i, 
            if ((cpu.FCr[31].u32 & 0x800000) == 0)
            {
                cpu.runState->isBranching = 1;
                cpu.runState->GlobalNewIndex = op.bTarget; // cpu.runState->GlobalIndex + op.Imm + 1;
            }
            else
            {
                cpu.runState->GlobalIndex += 1;
            }
            return 0;
        } //----------bc1fl

        public static int _BC1T(EE cpu, ref R5900.ICacheEntry op){
            //bc1t %i
            //1-> %i, 
            if ((cpu.FCr[31].u32 & 0x800000) != 0)
            {
                cpu.runState->isBranching = 1;
                cpu.runState->GlobalNewIndex = op.bTarget; // cpu.runState->GlobalIndex + op.Imm + 1;
            }
            return 0;
        } //----------bc1t

        public static int _BC1TL(EE cpu, ref R5900.ICacheEntry op){
            //bc1tl %i
            //1-> %i, 
            if ((cpu.FCr[31].u32 & 0x800000) != 0)
            {
                cpu.runState->isBranching = 1;
                cpu.runState->GlobalNewIndex = op.bTarget; // cpu.runState->GlobalIndex + op.Imm + 1;
            }
            else
            {
                cpu.runState->GlobalIndex += 1;
            }
            return 0;
        } //----------bc1tl

        public static int _ABS_S(EE cpu, ref R5900.ICacheEntry op){
            //abs.s fd, fs
            //2-> fs, fd, 
            cpu.FPr[op.Fd].u32 = cpu.FPr[op.Fs].u32 & 0x7FFFFFFFu;
            cpu.FCr[31].u32 &= ~(FpuFlagO | FpuFlagU);

            return 0;
        } //----------abs.s

        public static int _ADD_S(EE cpu, ref R5900.ICacheEntry op){
            //add.s fd, fs, ft
            //3-> ft, fs, fd, 
            FpuAdd(cpu, ref cpu.FPr[op.Fd], cpu.FPr[op.Fs].u32, cpu.FPr[op.Ft].u32, FpuFlagO | FpuFlagSO, FpuFlagU | FpuFlagSU);
            return 0;
        } //----------add.s

        public static int _SUB_S(EE cpu, ref R5900.ICacheEntry op){
            //sub.s fd, fs, ft
            //3-> ft, fs, fd, 
            FpuSub(cpu, ref cpu.FPr[op.Fd], cpu.FPr[op.Fs].u32, cpu.FPr[op.Ft].u32, FpuFlagO | FpuFlagSO, FpuFlagU | FpuFlagSU);
            return 0;
        } //----------sub.s

        public static int _ADDA_S(EE cpu, ref R5900.ICacheEntry op){
            //adda.s fs, ft
            //2-> ft, fs, 
            FpuAdd(cpu, ref cpu.rFAcc, cpu.FPr[op.Fs].u32, cpu.FPr[op.Ft].u32, FpuFlagO | FpuFlagSO, FpuFlagU | FpuFlagSU);
            return 0;
        } //----------adda.s

        public static int _SUBA_S(EE cpu, ref R5900.ICacheEntry op){
            //suba.s fs, ft I
            //2-> ft, fs, 
            FpuSub(cpu, ref cpu.rFAcc, cpu.FPr[op.Fs].u32, cpu.FPr[op.Ft].u32, FpuFlagO | FpuFlagSO, FpuFlagU | FpuFlagSU);
            return 0;
        } //----------suba.s

        public static int _MOV_S(EE cpu, ref R5900.ICacheEntry op){
            //mov.s fd, fs
            //2-> fs, fd, 
            cpu.FPr[op.Fd].u32 = cpu.FPr[op.Fs].u32;
            return 0;
        } //----------mov.s

        public static int _SQRT_S(EE cpu, ref R5900.ICacheEntry op){
            //sqrt.s fd, ft
            //2-> ft, fd, 
            uint ft = cpu.FPr[op.Ft].u32;
            ref RegisterFloat fd = ref cpu.FPr[op.Fd];
            cpu.FCr[31].u32 &= ~(FpuFlagI | FpuFlagD);
            if ((ft & 0x7F800000u) == 0)
                fd.u32 = ft & 0x80000000u;
            else if ((ft & 0x80000000u) != 0)
            {
                cpu.FCr[31].u32 |= FpuFlagI | FpuFlagSI;
                SetFpuFloat(ref fd, SqrtNearest(Math.Abs(FpuDouble(ft))));
            }
            else
            {
                SetFpuFloat(ref fd, SqrtNearest(FpuDouble(ft)));
            }
            return 0;
        } //----------sqrt.s

        public static int _RSQRT_S(EE cpu, ref R5900.ICacheEntry op){
            //rsqrt.s fd, fs, ft
            //3-> ft, fs, fd, 
            uint ft = cpu.FPr[op.Ft].u32;
            uint fs = cpu.FPr[op.Fs].u32;
            ref RegisterFloat fd = ref cpu.FPr[op.Fd];
            cpu.FCr[31].u32 &= ~(FpuFlagD | FpuFlagI);
            if ((ft & 0x7F800000u) == 0)
            {
                cpu.FCr[31].u32 |= FpuFlagD | FpuFlagSD;
                fd.u32 = (ft & 0x80000000u) | PosFmax;
            }
            else if ((ft & 0x80000000u) != 0)
            {
                cpu.FCr[31].u32 |= FpuFlagI | FpuFlagSI;
                float root = (float)Math.Sqrt(Math.Abs(FpuDouble(ft)));
                SetFpuFloat(ref fd, FpuDouble(fs) / FpuDouble(unchecked((uint)BitConverter.SingleToInt32Bits(root))));
                NormalizeFpuResult(cpu, ref fd, 0, 0);
            }
            else
            {
                SetFpuFloat(ref fd, FpuDouble(fs) / (float)Math.Sqrt(FpuDouble(ft)));
                NormalizeFpuResult(cpu, ref fd, 0, 0);
            }
            return 0;
        } //----------rsqrt.s

        public static int _MAX_S(EE cpu, ref R5900.ICacheEntry op){
            //max.s fd, fs, ft
            //3-> ft, fs, fd, 
            uint fs=cpu.FPr[op.Fs].u32, ft=cpu.FPr[op.Ft].u32;
            cpu.FPr[op.Fd].u32=((int)fs<0&&(int)ft<0)?((int)fs<(int)ft?fs:ft):((int)fs>(int)ft?fs:ft);
            cpu.FCr[31].u32 &= ~(FpuFlagO | FpuFlagU);

            return 0;
        } //----------max.s

        public static int _MIN_S(EE cpu, ref R5900.ICacheEntry op){
            //min.s fd, fs, ft
            //3-> ft, fs, fd, 
            uint fs=cpu.FPr[op.Fs].u32, ft=cpu.FPr[op.Ft].u32;
            cpu.FPr[op.Fd].u32=((int)fs<0&&(int)ft<0)?((int)fs>(int)ft?fs:ft):((int)fs<(int)ft?fs:ft);
            cpu.FCr[31].u32 &= ~(FpuFlagO | FpuFlagU);

            return 0;
        } //----------min.s

        public static int _NEG_S(EE cpu, ref R5900.ICacheEntry op){
            //neg.s fd, fs
            //2-> fs, fd, 
            cpu.FPr[op.Fd].u32 = cpu.FPr[op.Fs].u32 ^ 0x80000000u;
            cpu.FCr[31].u32 &= ~(FpuFlagO | FpuFlagU);

            return 0;
        } //----------neg.s

        public static int _MUL_S(EE cpu, ref R5900.ICacheEntry op){
            //mul.s fd, fs, ft
            //3-> ft, fs, fd, 
            FpuMul(cpu, ref cpu.FPr[op.Fd], cpu.FPr[op.Fs].u32, cpu.FPr[op.Ft].u32, FpuFlagO | FpuFlagSO, FpuFlagU | FpuFlagSU);
            return 0;
        } //----------mul.s

        public static int _MULA_S(EE cpu, ref R5900.ICacheEntry op){
            //mula.s fs, ft
            //2-> ft, fs, 
            FpuMul(cpu, ref cpu.rFAcc, cpu.FPr[op.Fs].u32, cpu.FPr[op.Ft].u32, FpuFlagO | FpuFlagSO, FpuFlagU | FpuFlagSU);
            return 0;
        } //----------mula.s

        public static int _MADD_S(EE cpu, ref R5900.ICacheEntry op){
            //madd.s fd, fs, ft
            //3-> ft, fs, fd, 
            float product = FpuDouble(cpu.FPr[op.Ft].u32) * FpuDouble(cpu.FPr[op.Fs].u32);
            uint productBits = unchecked((uint)BitConverter.SingleToInt32Bits(product));
            FpuAdd(cpu, ref cpu.FPr[op.Fd], cpu.FAcc->u32, productBits, FpuFlagO | FpuFlagSO, FpuFlagU | FpuFlagSU);
            return 0;
        } //----------madd.s

        public static int _MADDA_S(EE cpu, ref R5900.ICacheEntry op){
            //madda.s fs, ft
            //2-> ft, fs, 
            float product = FpuDouble(cpu.FPr[op.Ft].u32) * FpuDouble(cpu.FPr[op.Fs].u32);
            uint productBits = unchecked((uint)BitConverter.SingleToInt32Bits(product));
            FpuAdd(cpu, ref cpu.rFAcc, cpu.FAcc->u32, productBits, FpuFlagO | FpuFlagSO, FpuFlagU | FpuFlagSU);
            return 0;
        } //----------madda.s

        public static int _MSUB_S(EE cpu, ref R5900.ICacheEntry op){
            //msub.s fd, fs, ft
            //3-> ft, fs, fd, 
            float product = FpuDouble(cpu.FPr[op.Ft].u32) * FpuDouble(cpu.FPr[op.Fs].u32);
            uint productBits = unchecked((uint)BitConverter.SingleToInt32Bits(product));
            FpuSub(cpu, ref cpu.FPr[op.Fd], cpu.FAcc->u32, productBits, FpuFlagO | FpuFlagSO, FpuFlagU | FpuFlagSU);
            return 0;
        } //----------msub.s

        public static int _MSUBA_S(EE cpu, ref R5900.ICacheEntry op){
            //msuba.s fs, ft
            //2-> ft, fs, 
            float product = FpuDouble(cpu.FPr[op.Ft].u32) * FpuDouble(cpu.FPr[op.Fs].u32);
            uint productBits = unchecked((uint)BitConverter.SingleToInt32Bits(product));
            FpuSub(cpu, ref cpu.rFAcc, cpu.FAcc->u32, productBits, FpuFlagO | FpuFlagSO, FpuFlagU | FpuFlagSU);
            return 0;
        } //----------msuba.s

        public static int _DIV_S(EE cpu, ref R5900.ICacheEntry op){
            //div.s fd, fs, ft
            //3-> ft, fs, fd, 
            uint ft = cpu.FPr[op.Ft].u32;
            uint fs = cpu.FPr[op.Fs].u32;
            ref RegisterFloat fd = ref cpu.FPr[op.Fd];
            cpu.FCr[31].u32 &= ~(FpuFlagD | FpuFlagI);

            if ((ft & 0x7F800000u) == 0)
            {
                cpu.FCr[31].u32 |= ((fs & 0x7F800000u) == 0) ? (FpuFlagI | FpuFlagSI) : (FpuFlagD | FpuFlagSD);
                fd.u32 = ((ft ^ fs) & 0x80000000u) | PosFmax;
                return 0;
            }

            SetFpuFloat(ref fd, DivNearest(FpuDouble(fs), FpuDouble(ft)));
            NormalizeFpuResult(cpu, ref fd, 0, 0);
            return 0;
        } //----------div.s

        public static int _CVT_S_W(EE cpu, ref R5900.ICacheEntry op){
            //cvt.s.w fd, fs
            //2-> fs, fd, 
            ref RegisterFloat fd = ref cpu.FPr[op.Fd];
            SetFpuFloat(ref fd, (float)cpu.FPr[op.Fs].s32);
            SetFpuFloat(ref fd, FpuDouble(fd.u32));

            return 0;
        } //----------cvt.s.w

        public static int _CVT_W_S(EE cpu, ref R5900.ICacheEntry op){
            //cvt.w.s fd, fs
            //2-> fs, fd, 
            uint fs = cpu.FPr[op.Fs].u32;
            if ((fs & 0x7F800000u) <= 0x4E800000u)
                cpu.FPr[op.Fd].s32 = (int)cpu.FPr[op.Fs].f32;
            else if ((fs & 0x80000000u) == 0)
                cpu.FPr[op.Fd].u32 = 0x7FFFFFFFu;
            else
                cpu.FPr[op.Fd].u32 = 0x80000000u;

            return 0;
        } //----------cvt.w.s

        public static int _C_EQ_S(EE cpu, ref R5900.ICacheEntry op){
            //c.eq.s fs, ft
            //2-> ft, fs, 
            if (FpuDouble(cpu.FPr[op.Fs].u32) == FpuDouble(cpu.FPr[op.Ft].u32))
                cpu.FCr[31].u32 |= FpuFlagC;
            else
                cpu.FCr[31].u32 &= ~FpuFlagC;

            return 0;
        } //----------c.eq.s

        public static int _C_LE_S(EE cpu, ref R5900.ICacheEntry op){
            //c.le.s fs, ft
            //2-> ft, fs, 
            if (FpuDouble(cpu.FPr[op.Fs].u32) <= FpuDouble(cpu.FPr[op.Ft].u32))
                cpu.FCr[31].u32 |= FpuFlagC;
            else
                cpu.FCr[31].u32 &= ~FpuFlagC;

            return 0;
        } //----------c.le.s

        public static int _C_LT_S(EE cpu, ref R5900.ICacheEntry op){
            //c.lt.s fs, ft
            //2-> ft, fs, 
            if (FpuDouble(cpu.FPr[op.Fs].u32) < FpuDouble(cpu.FPr[op.Ft].u32))
                cpu.FCr[31].u32 |= FpuFlagC;
            else
                cpu.FCr[31].u32 &= ~FpuFlagC;

            return 0;
        } //----------c.lt.s

        public static int _C_F_S(EE cpu, ref R5900.ICacheEntry op){
            //c.f.s fs, ft
            //2-> ft, fs, 
            cpu.FCr[31].u32 &= ~FpuFlagC;
            return 0;
        } //----------c.f.s
        public static int _CFC1(EE cpu, ref R5900.ICacheEntry op){
            //cfc1 rt, fs
            //2-> rt, fs
            int rt = op.Rt;
            int fs = op.Fs;

            if (rt == 0)
                return 0;

            // FCR31 reads with its always-zero bits clear and its always-one bits (24, 0)
            // set; FCR0 is implementation 0x2E, revision 0x30.
            cpu.GPr[rt].s64_1 = fs switch
            {
                31 => (int)((cpu.FCr[31].u32 & 0x0083C078u) | 0x01000001u),
                0 => 0x2E30,
                _ => 0
            };

            return 0;
        } //----------cfc1

        public static int _CTC1(EE cpu, ref R5900.ICacheEntry op){
            //ctc1 rt, fs
            //2-> rt, fs

            if (op.Fs == 31)
                cpu.FCr[31].u32 = cpu.GPr[op.Rt].u32_1;

            return 0;
        } //----------ctc1
    }
}
