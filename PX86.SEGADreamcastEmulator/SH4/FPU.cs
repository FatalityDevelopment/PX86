using ISA = PX86.SH4;

namespace PX86.SEGADreamcastEmulator.SH4
{
    public unsafe partial class SH4
    {
        // SH4 default quiet NaNs (mantissa MSB clear).
        private const uint QNaN32 = 0x7FBFFFFFu;
        private const ulong QNaN64 = 0x7FF7FFFFFFFFFFFFul;

        // FPSCR.DN=1 reads denormal sources as zero and flushes denormal results.
        // FPSCR.RM=1 (round to zero) is derived from the round-to-nearest result and
        // the sign of the residual (exact - result).

        //======================================================================== Arithmetic
        private static int _ASM_FADD(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if ((r[SR].u32 & SR_FD) != 0) return EXC_FPU_DISABLE;
            uint fpscr = r[FPSCR].u32;
            bool dn = (fpscr & FPSCR_DN) != 0, rz = (fpscr & FPSCR_RM) == 1;
            if ((fpscr & FPSCR_PR) == 0)
            {
                float a = r[FR0 + i.Reg1].f32, b = r[FR0 + i.Reg0].f32;
                if (dn && float.IsSubnormal(a)) a = float.IsNegative(a) ? -0f : 0f;
                if (dn && float.IsSubnormal(b)) b = float.IsNegative(b) ? -0f : 0f;
                float s = a + b;
                double e = 0;
                if (float.IsFinite(a) && float.IsFinite(b))
                {
                    // Two-sum in double: exact whichever operand is the small one.
                    double sum = (double)a + b, bb = sum - a;
                    e = float.IsInfinity(s) ? -(double)s : (sum - s) + ((a - (sum - bb)) + (b - bb));
                }
                if (rz && e != 0 && !double.IsNaN(e))
                {
                    if (s > 0 && e < 0) s = MathF.BitDecrement(s);
                    else if (s < 0 && e > 0) s = MathF.BitIncrement(s);
                }
                if (float.IsNaN(s)) r[FR0 + i.Reg1].u32 = QNaN32;
                else
                {
                    if (dn && float.IsSubnormal(s)) s = float.IsNegative(s) ? -0f : 0f;
                    r[FR0 + i.Reg1].f32 = s;
                }
            }
            else
            {
                uint n = i.Reg1 & 0xE, m = i.Reg0 & 0xE;
                double a = BitConverter.UInt64BitsToDouble(((ulong)r[FR0 + n].u32 << 32) | r[FR0 + n + 1].u32);
                double b = BitConverter.UInt64BitsToDouble(((ulong)r[FR0 + m].u32 << 32) | r[FR0 + m + 1].u32);
                if (dn && double.IsSubnormal(a)) a = double.IsNegative(a) ? -0.0 : 0.0;
                if (dn && double.IsSubnormal(b)) b = double.IsNegative(b) ? -0.0 : 0.0;
                double s = a + b;
                double e = 0;
                if (double.IsFinite(a) && double.IsFinite(b))
                {
                    double bb = s - a;
                    e = (a - (s - bb)) + (b - bb);
                    if (double.IsInfinity(s)) e = -s;
                }
                if (rz && e != 0 && !double.IsNaN(e))
                {
                    if (s > 0 && e < 0) s = Math.BitDecrement(s);
                    else if (s < 0 && e > 0) s = Math.BitIncrement(s);
                }
                ulong bits;
                if (double.IsNaN(s)) bits = QNaN64;
                else
                {
                    if (dn && double.IsSubnormal(s)) s = double.IsNegative(s) ? -0.0 : 0.0;
                    bits = BitConverter.DoubleToUInt64Bits(s);
                }
                r[FR0 + n].u32 = (uint)(bits >> 32);
                r[FR0 + n + 1].u32 = (uint)bits;
            }
            return 0;
        }

        private static int _ASM_FSUB(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if ((r[SR].u32 & SR_FD) != 0) return EXC_FPU_DISABLE;
            uint fpscr = r[FPSCR].u32;
            bool dn = (fpscr & FPSCR_DN) != 0, rz = (fpscr & FPSCR_RM) == 1;
            if ((fpscr & FPSCR_PR) == 0)
            {
                float a = r[FR0 + i.Reg1].f32, b = r[FR0 + i.Reg0].f32;
                if (dn && float.IsSubnormal(a)) a = float.IsNegative(a) ? -0f : 0f;
                if (dn && float.IsSubnormal(b)) b = float.IsNegative(b) ? -0f : 0f;
                b = -b;
                float s = a + b;
                double e = 0;
                if (float.IsFinite(a) && float.IsFinite(b))
                {
                    // Two-sum in double: exact whichever operand is the small one.
                    double sum = (double)a + b, bb = sum - a;
                    e = float.IsInfinity(s) ? -(double)s : (sum - s) + ((a - (sum - bb)) + (b - bb));
                }
                if (rz && e != 0 && !double.IsNaN(e))
                {
                    if (s > 0 && e < 0) s = MathF.BitDecrement(s);
                    else if (s < 0 && e > 0) s = MathF.BitIncrement(s);
                }
                if (float.IsNaN(s)) r[FR0 + i.Reg1].u32 = QNaN32;
                else
                {
                    if (dn && float.IsSubnormal(s)) s = float.IsNegative(s) ? -0f : 0f;
                    r[FR0 + i.Reg1].f32 = s;
                }
            }
            else
            {
                uint n = i.Reg1 & 0xE, m = i.Reg0 & 0xE;
                double a = BitConverter.UInt64BitsToDouble(((ulong)r[FR0 + n].u32 << 32) | r[FR0 + n + 1].u32);
                double b = BitConverter.UInt64BitsToDouble(((ulong)r[FR0 + m].u32 << 32) | r[FR0 + m + 1].u32);
                if (dn && double.IsSubnormal(a)) a = double.IsNegative(a) ? -0.0 : 0.0;
                if (dn && double.IsSubnormal(b)) b = double.IsNegative(b) ? -0.0 : 0.0;
                b = -b;
                double s = a + b;
                double e = 0;
                if (double.IsFinite(a) && double.IsFinite(b))
                {
                    double bb = s - a;
                    e = (a - (s - bb)) + (b - bb);
                    if (double.IsInfinity(s)) e = -s;
                }
                if (rz && e != 0 && !double.IsNaN(e))
                {
                    if (s > 0 && e < 0) s = Math.BitDecrement(s);
                    else if (s < 0 && e > 0) s = Math.BitIncrement(s);
                }
                ulong bits;
                if (double.IsNaN(s)) bits = QNaN64;
                else
                {
                    if (dn && double.IsSubnormal(s)) s = double.IsNegative(s) ? -0.0 : 0.0;
                    bits = BitConverter.DoubleToUInt64Bits(s);
                }
                r[FR0 + n].u32 = (uint)(bits >> 32);
                r[FR0 + n + 1].u32 = (uint)bits;
            }
            return 0;
        }

        private static int _ASM_FMUL(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if ((r[SR].u32 & SR_FD) != 0) return EXC_FPU_DISABLE;
            uint fpscr = r[FPSCR].u32;
            bool dn = (fpscr & FPSCR_DN) != 0, rz = (fpscr & FPSCR_RM) == 1;
            if ((fpscr & FPSCR_PR) == 0)
            {
                float a = r[FR0 + i.Reg1].f32, b = r[FR0 + i.Reg0].f32;
                if (dn && float.IsSubnormal(a)) a = float.IsNegative(a) ? -0f : 0f;
                if (dn && float.IsSubnormal(b)) b = float.IsNegative(b) ? -0f : 0f;
                float p = a * b;
                double e = float.IsFinite(a) && float.IsFinite(b) ? Math.FusedMultiplyAdd(a, b, -(double)p) : 0;
                if (rz && e != 0 && !double.IsNaN(e))
                {
                    if (p > 0 && e < 0) p = MathF.BitDecrement(p);
                    else if (p < 0 && e > 0) p = MathF.BitIncrement(p);
                }
                if (float.IsNaN(p)) r[FR0 + i.Reg1].u32 = QNaN32;
                else
                {
                    if (dn && float.IsSubnormal(p)) p = float.IsNegative(p) ? -0f : 0f;
                    r[FR0 + i.Reg1].f32 = p;
                }
            }
            else
            {
                uint n = i.Reg1 & 0xE, m = i.Reg0 & 0xE;
                double a = BitConverter.UInt64BitsToDouble(((ulong)r[FR0 + n].u32 << 32) | r[FR0 + n + 1].u32);
                double b = BitConverter.UInt64BitsToDouble(((ulong)r[FR0 + m].u32 << 32) | r[FR0 + m + 1].u32);
                if (dn && double.IsSubnormal(a)) a = double.IsNegative(a) ? -0.0 : 0.0;
                if (dn && double.IsSubnormal(b)) b = double.IsNegative(b) ? -0.0 : 0.0;
                double p = a * b;
                double e = 0;
                if (double.IsFinite(a) && double.IsFinite(b))
                    e = double.IsInfinity(p) ? -p : Math.FusedMultiplyAdd(a, b, -p);
                if (rz && e != 0 && !double.IsNaN(e))
                {
                    if (p > 0 && e < 0) p = Math.BitDecrement(p);
                    else if (p < 0 && e > 0) p = Math.BitIncrement(p);
                }
                ulong bits;
                if (double.IsNaN(p)) bits = QNaN64;
                else
                {
                    if (dn && double.IsSubnormal(p)) p = double.IsNegative(p) ? -0.0 : 0.0;
                    bits = BitConverter.DoubleToUInt64Bits(p);
                }
                r[FR0 + n].u32 = (uint)(bits >> 32);
                r[FR0 + n + 1].u32 = (uint)bits;
            }
            return 0;
        }

        private static int _ASM_FDIV(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if ((r[SR].u32 & SR_FD) != 0) return EXC_FPU_DISABLE;
            uint fpscr = r[FPSCR].u32;
            bool dn = (fpscr & FPSCR_DN) != 0, rz = (fpscr & FPSCR_RM) == 1;
            if ((fpscr & FPSCR_PR) == 0)
            {
                float a = r[FR0 + i.Reg1].f32, b = r[FR0 + i.Reg0].f32;
                if (dn && float.IsSubnormal(a)) a = float.IsNegative(a) ? -0f : 0f;
                if (dn && float.IsSubnormal(b)) b = float.IsNegative(b) ? -0f : 0f;
                float q = a / b;
                double e = 0;
                if (float.IsFinite(a) && float.IsFinite(b) && b != 0)
                    e = Math.FusedMultiplyAdd(-(double)q, b, a) * Math.Sign(b);
                if (rz && e != 0 && !double.IsNaN(e))
                {
                    if (q > 0 && e < 0) q = MathF.BitDecrement(q);
                    else if (q < 0 && e > 0) q = MathF.BitIncrement(q);
                }
                if (float.IsNaN(q)) r[FR0 + i.Reg1].u32 = QNaN32;
                else
                {
                    if (dn && float.IsSubnormal(q)) q = float.IsNegative(q) ? -0f : 0f;
                    r[FR0 + i.Reg1].f32 = q;
                }
            }
            else
            {
                uint n = i.Reg1 & 0xE, m = i.Reg0 & 0xE;
                double a = BitConverter.UInt64BitsToDouble(((ulong)r[FR0 + n].u32 << 32) | r[FR0 + n + 1].u32);
                double b = BitConverter.UInt64BitsToDouble(((ulong)r[FR0 + m].u32 << 32) | r[FR0 + m + 1].u32);
                if (dn && double.IsSubnormal(a)) a = double.IsNegative(a) ? -0.0 : 0.0;
                if (dn && double.IsSubnormal(b)) b = double.IsNegative(b) ? -0.0 : 0.0;
                double q = a / b;
                double e = 0;
                if (double.IsFinite(a) && double.IsFinite(b) && b != 0)
                    e = double.IsInfinity(q) ? -q : Math.FusedMultiplyAdd(-q, b, a) * Math.Sign(b);
                if (rz && e != 0 && !double.IsNaN(e))
                {
                    if (q > 0 && e < 0) q = Math.BitDecrement(q);
                    else if (q < 0 && e > 0) q = Math.BitIncrement(q);
                }
                ulong bits;
                if (double.IsNaN(q)) bits = QNaN64;
                else
                {
                    if (dn && double.IsSubnormal(q)) q = double.IsNegative(q) ? -0.0 : 0.0;
                    bits = BitConverter.DoubleToUInt64Bits(q);
                }
                r[FR0 + n].u32 = (uint)(bits >> 32);
                r[FR0 + n + 1].u32 = (uint)bits;
            }
            return 0;
        }

        private static int _ASM_FSQRT(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if ((r[SR].u32 & SR_FD) != 0) return EXC_FPU_DISABLE;
            uint fpscr = r[FPSCR].u32;
            bool dn = (fpscr & FPSCR_DN) != 0, rz = (fpscr & FPSCR_RM) == 1;
            if ((fpscr & FPSCR_PR) == 0)
            {
                float a = r[FR0 + i.Reg0].f32;
                if (dn && float.IsSubnormal(a)) a = float.IsNegative(a) ? -0f : 0f;
                float q = MathF.Sqrt(a);
                double e = float.IsFinite(q) && a > 0 ? Math.FusedMultiplyAdd(-(double)q, q, a) : 0;
                if (rz && e != 0 && !double.IsNaN(e))
                {
                    if (q > 0 && e < 0) q = MathF.BitDecrement(q);
                    else if (q < 0 && e > 0) q = MathF.BitIncrement(q);
                }
                if (float.IsNaN(q)) r[FR0 + i.Reg0].u32 = QNaN32;
                else
                {
                    if (dn && float.IsSubnormal(q)) q = float.IsNegative(q) ? -0f : 0f;
                    r[FR0 + i.Reg0].f32 = q;
                }
            }
            else
            {
                uint n = i.Reg0 & 0xE;
                double a = BitConverter.UInt64BitsToDouble(((ulong)r[FR0 + n].u32 << 32) | r[FR0 + n + 1].u32);
                if (dn && double.IsSubnormal(a)) a = double.IsNegative(a) ? -0.0 : 0.0;
                double q = Math.Sqrt(a);
                double e = double.IsFinite(q) && a > 0 ? Math.FusedMultiplyAdd(-q, q, a) : 0;
                if (rz && e != 0 && !double.IsNaN(e))
                {
                    if (q > 0 && e < 0) q = Math.BitDecrement(q);
                    else if (q < 0 && e > 0) q = Math.BitIncrement(q);
                }
                ulong bits;
                if (double.IsNaN(q)) bits = QNaN64;
                else
                {
                    if (dn && double.IsSubnormal(q)) q = double.IsNegative(q) ? -0.0 : 0.0;
                    bits = BitConverter.DoubleToUInt64Bits(q);
                }
                r[FR0 + n].u32 = (uint)(bits >> 32);
                r[FR0 + n + 1].u32 = (uint)bits;
            }
            return 0;
        }

        private static int _ASM_FMAC(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if ((r[SR].u32 & SR_FD) != 0) return EXC_FPU_DISABLE;
            uint fpscr = r[FPSCR].u32;
            if ((fpscr & FPSCR_PR) != 0) return EXC_ILLEGAL;
            bool dn = (fpscr & FPSCR_DN) != 0;
            float a = r[FR0].f32, b = r[FR0 + i.Reg0].f32, c = r[FR0 + i.Reg1].f32;
            if (dn && float.IsSubnormal(a)) a = float.IsNegative(a) ? -0f : 0f;
            if (dn && float.IsSubnormal(b)) b = float.IsNegative(b) ? -0f : 0f;
            if (dn && float.IsSubnormal(c)) c = float.IsNegative(c) ? -0f : 0f;
            float s = MathF.FusedMultiplyAdd(a, b, c);
            // The product is exact in double; the two-sum keeps what adding c loses, so the
            // residual's sign is exact.
            double e = 0;
            if (float.IsFinite(a) && float.IsFinite(b) && float.IsFinite(c))
            {
                double product = (double)a * b, sum = product + c, cc = sum - product;
                e = float.IsInfinity(s) ? -(double)s : (sum - s) + ((product - (sum - cc)) + (c - cc));
            }
            if ((fpscr & FPSCR_RM) == 1 && e != 0 && !double.IsNaN(e))
            {
                if (s > 0 && e < 0) s = MathF.BitDecrement(s);
                else if (s < 0 && e > 0) s = MathF.BitIncrement(s);
            }
            if (float.IsNaN(s)) r[FR0 + i.Reg1].u32 = QNaN32;
            else
            {
                if (dn && float.IsSubnormal(s)) s = float.IsNegative(s) ? -0f : 0f;
                r[FR0 + i.Reg1].f32 = s;
            }
            return 0;
        }

        private static int _ASM_FABS(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if ((r[SR].u32 & SR_FD) != 0) return EXC_FPU_DISABLE;
            uint n = (r[FPSCR].u32 & FPSCR_PR) == 0 ? i.Reg0 : i.Reg0 & 0xE;
            r[FR0 + n].u32 &= 0x7FFFFFFFu;
            return 0;
        }

        private static int _ASM_FNEG(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if ((r[SR].u32 & SR_FD) != 0) return EXC_FPU_DISABLE;
            uint n = (r[FPSCR].u32 & FPSCR_PR) == 0 ? i.Reg0 : i.Reg0 & 0xE;
            r[FR0 + n].u32 ^= 0x80000000u;
            return 0;
        }

        private static int _ASM_FCMP_EQ(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if ((r[SR].u32 & SR_FD) != 0) return EXC_FPU_DISABLE;
            uint fpscr = r[FPSCR].u32;
            bool dn = (fpscr & FPSCR_DN) != 0;
            bool t;
            if ((fpscr & FPSCR_PR) == 0)
            {
                float a = r[FR0 + i.Reg1].f32, b = r[FR0 + i.Reg0].f32;
                if (dn && float.IsSubnormal(a)) a = float.IsNegative(a) ? -0f : 0f;
                if (dn && float.IsSubnormal(b)) b = float.IsNegative(b) ? -0f : 0f;
                t = a == b;
            }
            else
            {
                uint n = i.Reg1 & 0xE, m = i.Reg0 & 0xE;
                double a = BitConverter.UInt64BitsToDouble(((ulong)r[FR0 + n].u32 << 32) | r[FR0 + n + 1].u32);
                double b = BitConverter.UInt64BitsToDouble(((ulong)r[FR0 + m].u32 << 32) | r[FR0 + m + 1].u32);
                if (dn && double.IsSubnormal(a)) a = double.IsNegative(a) ? -0.0 : 0.0;
                if (dn && double.IsSubnormal(b)) b = double.IsNegative(b) ? -0.0 : 0.0;
                t = a == b;
            }
            r[SR].u32 = (r[SR].u32 & ~SR_T) | (t ? SR_T : 0u);
            return 0;
        }

        private static int _ASM_FCMP_GT(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if ((r[SR].u32 & SR_FD) != 0) return EXC_FPU_DISABLE;
            uint fpscr = r[FPSCR].u32;
            bool dn = (fpscr & FPSCR_DN) != 0;
            bool t;
            if ((fpscr & FPSCR_PR) == 0)
            {
                float a = r[FR0 + i.Reg1].f32, b = r[FR0 + i.Reg0].f32;
                if (dn && float.IsSubnormal(a)) a = float.IsNegative(a) ? -0f : 0f;
                if (dn && float.IsSubnormal(b)) b = float.IsNegative(b) ? -0f : 0f;
                t = a > b;
            }
            else
            {
                uint n = i.Reg1 & 0xE, m = i.Reg0 & 0xE;
                double a = BitConverter.UInt64BitsToDouble(((ulong)r[FR0 + n].u32 << 32) | r[FR0 + n + 1].u32);
                double b = BitConverter.UInt64BitsToDouble(((ulong)r[FR0 + m].u32 << 32) | r[FR0 + m + 1].u32);
                if (dn && double.IsSubnormal(a)) a = double.IsNegative(a) ? -0.0 : 0.0;
                if (dn && double.IsSubnormal(b)) b = double.IsNegative(b) ? -0.0 : 0.0;
                t = a > b;
            }
            r[SR].u32 = (r[SR].u32 & ~SR_T) | (t ? SR_T : 0u);
            return 0;
        }

        //======================================================================== Conversion
        private static int _ASM_FLOAT(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if ((r[SR].u32 & SR_FD) != 0) return EXC_FPU_DISABLE;
            uint fpscr = r[FPSCR].u32;
            int value = r[FPUL].s32;
            if ((fpscr & FPSCR_PR) == 0)
            {
                float f = value;
                double e = (double)value - f;
                if ((fpscr & FPSCR_RM) == 1 && e != 0)
                {
                    if (f > 0 && e < 0) f = MathF.BitDecrement(f);
                    else if (f < 0 && e > 0) f = MathF.BitIncrement(f);
                }
                r[FR0 + i.Reg0].f32 = f;
            }
            else
            {
                // Every 32-bit integer is exact in double precision.
                uint n = i.Reg0 & 0xE;
                ulong bits = BitConverter.DoubleToUInt64Bits(value);
                r[FR0 + n].u32 = (uint)(bits >> 32);
                r[FR0 + n + 1].u32 = (uint)bits;
            }
            return 0;
        }

        private static int _ASM_FTRC(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if ((r[SR].u32 & SR_FD) != 0) return EXC_FPU_DISABLE;
            uint fpscr = r[FPSCR].u32;
            bool dn = (fpscr & FPSCR_DN) != 0;
            double v;
            if ((fpscr & FPSCR_PR) == 0)
            {
                float a = r[FR0 + i.Reg0].f32;
                if (dn && float.IsSubnormal(a)) a = float.IsNegative(a) ? -0f : 0f;
                v = a;
            }
            else
            {
                uint n = i.Reg0 & 0xE;
                v = BitConverter.UInt64BitsToDouble(((ulong)r[FR0 + n].u32 << 32) | r[FR0 + n + 1].u32);
                if (dn && double.IsSubnormal(v)) v = double.IsNegative(v) ? -0.0 : 0.0;
            }
            r[FPUL].s32 = double.IsNaN(v) || v <= int.MinValue ? int.MinValue
                : v >= 2147483648.0 ? int.MaxValue : (int)v;
            return 0;
        }

        private static int _ASM_FCNVSD(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if ((r[SR].u32 & SR_FD) != 0) return EXC_FPU_DISABLE;
            uint fpscr = r[FPSCR].u32;
            if ((fpscr & FPSCR_PR) == 0) return EXC_ILLEGAL;
            float f = r[FPUL].f32;
            if ((fpscr & FPSCR_DN) != 0 && float.IsSubnormal(f)) f = float.IsNegative(f) ? -0f : 0f;
            uint n = i.Reg0 * 2;
            ulong bits = float.IsNaN(f) ? QNaN64 : BitConverter.DoubleToUInt64Bits(f);
            r[FR0 + n].u32 = (uint)(bits >> 32);
            r[FR0 + n + 1].u32 = (uint)bits;
            return 0;
        }

        private static int _ASM_FCNVDS(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if ((r[SR].u32 & SR_FD) != 0) return EXC_FPU_DISABLE;
            uint fpscr = r[FPSCR].u32;
            if ((fpscr & FPSCR_PR) == 0) return EXC_ILLEGAL;
            bool dn = (fpscr & FPSCR_DN) != 0;
            uint n = i.Reg0 * 2;
            double d = BitConverter.UInt64BitsToDouble(((ulong)r[FR0 + n].u32 << 32) | r[FR0 + n + 1].u32);
            if (dn && double.IsSubnormal(d)) d = double.IsNegative(d) ? -0.0 : 0.0;
            float f = (float)d;
            double e = double.IsFinite(d) ? (float.IsInfinity(f) ? -(double)f : d - f) : 0;
            if ((fpscr & FPSCR_RM) == 1 && e != 0 && !double.IsNaN(e))
            {
                if (f > 0 && e < 0) f = MathF.BitDecrement(f);
                else if (f < 0 && e > 0) f = MathF.BitIncrement(f);
            }
            if (float.IsNaN(f)) r[FPUL].u32 = QNaN32;
            else
            {
                if (dn && float.IsSubnormal(f)) f = float.IsNegative(f) ? -0f : 0f;
                r[FPUL].f32 = f;
            }
            return 0;
        }

        //======================================================================== Vector / approximation
        private static int _ASM_FIPR(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if ((r[SR].u32 & SR_FD) != 0) return EXC_FPU_DISABLE;
            uint fpscr = r[FPSCR].u32;
            if ((fpscr & FPSCR_PR) != 0) return EXC_ILLEGAL;
            bool dn = (fpscr & FPSCR_DN) != 0;
            uint m = i.Reg0 * 4, n = i.Reg1 * 4;
            double sum = 0;
            for (uint k = 0; k < 4; k++)
            {
                float a = r[FR0 + m + k].f32, b = r[FR0 + n + k].f32;
                if (dn && float.IsSubnormal(a)) a = float.IsNegative(a) ? -0f : 0f;
                if (dn && float.IsSubnormal(b)) b = float.IsNegative(b) ? -0f : 0f;
                sum += (double)a * b;
            }
            float f = (float)sum;
            double e = double.IsFinite(sum) ? sum - f : 0;
            if ((fpscr & FPSCR_RM) == 1 && e != 0 && !double.IsNaN(e))
            {
                if (f > 0 && e < 0) f = MathF.BitDecrement(f);
                else if (f < 0 && e > 0) f = MathF.BitIncrement(f);
            }
            if (float.IsNaN(f)) r[FR0 + n + 3].u32 = QNaN32;
            else
            {
                if (dn && float.IsSubnormal(f)) f = float.IsNegative(f) ? -0f : 0f;
                r[FR0 + n + 3].f32 = f;
            }
            return 0;
        }

        private static int _ASM_FTRV(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if ((r[SR].u32 & SR_FD) != 0) return EXC_FPU_DISABLE;
            uint fpscr = r[FPSCR].u32;
            if ((fpscr & FPSCR_PR) != 0) return EXC_ILLEGAL;
            bool dn = (fpscr & FPSCR_DN) != 0, rz = (fpscr & FPSCR_RM) == 1;
            uint n = i.Reg0 * 4;
            float a0 = r[FR0 + n].f32, a1 = r[FR0 + n + 1].f32, a2 = r[FR0 + n + 2].f32, a3 = r[FR0 + n + 3].f32;
            if (dn && float.IsSubnormal(a0)) a0 = float.IsNegative(a0) ? -0f : 0f;
            if (dn && float.IsSubnormal(a1)) a1 = float.IsNegative(a1) ? -0f : 0f;
            if (dn && float.IsSubnormal(a2)) a2 = float.IsNegative(a2) ? -0f : 0f;
            if (dn && float.IsSubnormal(a3)) a3 = float.IsNegative(a3) ? -0f : 0f;
            double v0 = a0, v1 = a1, v2 = a2, v3 = a3;
            // All four results use the original vector, so they are written after the loop.
            uint* result = stackalloc uint[4];
            for (int k = 0; k < 4; k++)
            {
                double sum = r[XF0 + k].f32 * v0 + r[XF0 + 4 + k].f32 * v1 + r[XF0 + 8 + k].f32 * v2 + r[XF0 + 12 + k].f32 * v3;
                float f = (float)sum;
                double e = double.IsFinite(sum) ? sum - f : 0;
                if (rz && e != 0 && !double.IsNaN(e))
                {
                    if (f > 0 && e < 0) f = MathF.BitDecrement(f);
                    else if (f < 0 && e > 0) f = MathF.BitIncrement(f);
                }
                if (dn && float.IsSubnormal(f)) f = float.IsNegative(f) ? -0f : 0f;
                result[k] = float.IsNaN(f) ? QNaN32 : BitConverter.SingleToUInt32Bits(f);
            }
            for (uint k = 0; k < 4; k++)
                r[FR0 + n + k].u32 = result[k];
            return 0;
        }

        private static int _ASM_FSCA(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if ((r[SR].u32 & SR_FD) != 0) return EXC_FPU_DISABLE;
            if ((r[FPSCR].u32 & FPSCR_PR) != 0) return EXC_ILLEGAL;
            // 0x10000 units per full turn.
            double angle = (r[FPUL].u32 & 0xFFFFu) * (Math.PI * 2.0 / 65536.0);
            uint n = i.Reg0 * 2;
            r[FR0 + n].f32 = (float)Math.Sin(angle);
            r[FR0 + n + 1].f32 = (float)Math.Cos(angle);
            return 0;
        }

        private static int _ASM_FSRRA(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if ((r[SR].u32 & SR_FD) != 0) return EXC_FPU_DISABLE;
            uint fpscr = r[FPSCR].u32;
            if ((fpscr & FPSCR_PR) != 0) return EXC_ILLEGAL;
            bool dn = (fpscr & FPSCR_DN) != 0;
            float a = r[FR0 + i.Reg0].f32;
            if (dn && float.IsSubnormal(a)) a = float.IsNegative(a) ? -0f : 0f;
            float f = (float)(1.0 / Math.Sqrt(a));
            if (float.IsNaN(f)) r[FR0 + i.Reg0].u32 = QNaN32;
            else
            {
                if (dn && float.IsSubnormal(f)) f = float.IsNegative(f) ? -0f : 0f;
                r[FR0 + i.Reg0].f32 = f;
            }
            return 0;
        }

        //======================================================================== Constants / FPUL
        private static int _ASM_FLDI0(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if ((r[SR].u32 & SR_FD) != 0) return EXC_FPU_DISABLE;
            if ((r[FPSCR].u32 & FPSCR_PR) != 0) return EXC_ILLEGAL;
            r[FR0 + i.Reg0].u32 = 0;
            return 0;
        }

        private static int _ASM_FLDI1(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if ((r[SR].u32 & SR_FD) != 0) return EXC_FPU_DISABLE;
            if ((r[FPSCR].u32 & FPSCR_PR) != 0) return EXC_ILLEGAL;
            r[FR0 + i.Reg0].u32 = 0x3F800000u;
            return 0;
        }

        private static int _ASM_FLDS(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if ((r[SR].u32 & SR_FD) != 0) return EXC_FPU_DISABLE;
            r[FPUL].u32 = r[FR0 + i.Reg0].u32;
            return 0;
        }

        private static int _ASM_FSTS(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if ((r[SR].u32 & SR_FD) != 0) return EXC_FPU_DISABLE;
            r[FR0 + i.Reg0].u32 = r[FPUL].u32;
            return 0;
        }

        private static int _ASM_FRCHG(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if ((r[SR].u32 & SR_FD) != 0) return EXC_FPU_DISABLE;
            if ((r[FPSCR].u32 & FPSCR_PR) != 0) return EXC_ILLEGAL;
            cpu.SetFPSCR(r[FPSCR].u32 ^ FPSCR_FR);
            return 0;
        }

        private static int _ASM_FSCHG(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if ((r[SR].u32 & SR_FD) != 0) return EXC_FPU_DISABLE;
            if ((r[FPSCR].u32 & FPSCR_PR) != 0) return EXC_ILLEGAL;
            r[FPSCR].u32 ^= FPSCR_SZ;
            return 0;
        }

        //======================================================================== Moves
        // SZ=1 operands name register pairs: even = DRn (FR pair), odd = XDn (XF pair).
        private static int _ASM_FMOV(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if ((r[SR].u32 & SR_FD) != 0) return EXC_FPU_DISABLE;
            if ((r[FPSCR].u32 & FPSCR_SZ) == 0)
                r[FR0 + i.Reg1].u32 = r[FR0 + i.Reg0].u32;
            else
            {
                int src = (i.Reg0 & 1u) == 0 ? FR0 + (int)i.Reg0 : XF0 + (int)(i.Reg0 & 0xEu);
                int dst = (i.Reg1 & 1u) == 0 ? FR0 + (int)i.Reg1 : XF0 + (int)(i.Reg1 & 0xEu);
                uint hi = r[src].u32, lo = r[src + 1].u32;
                r[dst].u32 = hi;
                r[dst + 1].u32 = lo;
            }
            return 0;
        }

        // Forms: 0 @(R0,Rm),FRn  1 FRm,@(R0,Rn)  2 @Rm,FRn  3 @Rm+,FRn  4 FRm,@Rn  5 FRm,@-Rn.
        // Pair transfers: the lower address holds the even register.
        private static int _ASM_FMOV_S(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if ((r[SR].u32 & SR_FD) != 0) return EXC_FPU_DISABLE;
            bool pair = (r[FPSCR].u32 & FPSCR_SZ) != 0;
            uint form = i.Form;
            bool load = form == 0 || form == 2 || form == 3;
            uint field = load ? i.Reg1 : i.Reg0;
            uint address = form switch
            {
                0 => r[i.Reg0].u32 + r[R0].u32,
                1 => r[i.Reg1].u32 + r[R0].u32,
                2 or 3 => r[i.Reg0].u32,
                4 => r[i.Reg1].u32,
                5 => r[i.Reg1].u32 - (pair ? 8u : 4u),
                _ => 0
            };
            if (form > 5) return UnknownInstruction;
            int result;
            if (!pair)
            {
                if (load)
                {
                    // A faulting read leaves FRn unchanged for the exception handler.
                    result = cpu.tlb.TLB_Read(address, 32, out uint value);
                    if (result < 0) return result;
                    r[FR0 + field].u32 = value;
                }
                else
                {
                    result = cpu.tlb.TLB_Write(address, 32, r[FR0 + field].u32);
                    if (result < 0) return result;
                }
            }
            else
            {
                if ((address & 7u) != 0)
                {
                    cpu.tlb.hw.ccn.Tea = address;
                    return load ? EXC_ADDRESS_READ : EXC_ADDRESS_WRITE;
                }
                int pairReg = (field & 1u) == 0 ? FR0 + (int)field : XF0 + (int)(field & 0xEu);
                if (load)
                {
                    // Both words are read before either register changes.
                    result = cpu.tlb.TLB_Read(address, 32, out uint low);
                    if (result < 0) return result;
                    result = cpu.tlb.TLB_Read(address + 4, 32, out uint high);
                    if (result < 0) return result;
                    r[pairReg].u32 = low;
                    r[pairReg + 1].u32 = high;
                }
                else
                {
                    result = cpu.tlb.TLB_Write(address, 32, r[pairReg].u32);
                    if (result < 0) return result;
                    result = cpu.tlb.TLB_Write(address + 4, 32, r[pairReg + 1].u32);
                    if (result < 0) return result;
                }
            }
            if (form == 3) r[i.Reg0].u32 += pair ? 8u : 4u;
            else if (form == 5) r[i.Reg1].u32 = address;
            return 0;
        }
    }
}
