using RSPAssembly = PX86.RSP;

namespace PX86.N64Emulator
{
    public sealed unsafe partial class RSP
    {
        private static void _ASM_VAND(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            {
                ushort* registers = r.vector;
                ushort* vt = registers + (c.Vt << 3);
                if (c.Vd == c.Vt)
                {
                    ushort* snapshot = stackalloc ushort[8];
                    for (int lane = 0; lane < 8; lane++)
                        snapshot[lane] = vt[lane];
                    vt = snapshot;
                }
                int vsBase = c.Vs << 3;
                uint lanes = c.Flags2;
                for (int i = 0; i < 8; i++)
                {
                    ushort a = registers[vsBase + i];
                    int targetLane = (int)((lanes >> (i * 3)) & 7u);
                    ushort b = vt[targetLane];
                    ushort result = (ushort)(a & b);
                    r.WriteAccumulator(i, (r.ReadAccumulator(i) & ~0xffffL) | unchecked((ushort)(result)));
                    registers[(c.Vd << 3) + i] = result;
                }
            }
        }
        private static void _ASM_VNAND(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            {
                ushort* registers = r.vector;
                ushort* vt = registers + (c.Vt << 3);
                if (c.Vd == c.Vt)
                {
                    ushort* snapshot = stackalloc ushort[8];
                    for (int lane = 0; lane < 8; lane++)
                        snapshot[lane] = vt[lane];
                    vt = snapshot;
                }
                int vsBase = c.Vs << 3;
                uint lanes = c.Flags2;
                for (int i = 0; i < 8; i++)
                {
                    ushort a = registers[vsBase + i];
                    int targetLane = (int)((lanes >> (i * 3)) & 7u);
                    ushort b = vt[targetLane];
                    ushort result = (ushort)~(a & b);
                    r.WriteAccumulator(i, (r.ReadAccumulator(i) & ~0xffffL) | unchecked((ushort)(result)));
                    registers[(c.Vd << 3) + i] = result;
                }
            }
        }
        private static void _ASM_VOR(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            {
                ushort* registers = r.vector;
                ushort* vt = registers + (c.Vt << 3);
                if (c.Vd == c.Vt)
                {
                    ushort* snapshot = stackalloc ushort[8];
                    for (int lane = 0; lane < 8; lane++)
                        snapshot[lane] = vt[lane];
                    vt = snapshot;
                }
                int vsBase = c.Vs << 3;
                uint lanes = c.Flags2;
                for (int i = 0; i < 8; i++)
                {
                    ushort a = registers[vsBase + i];
                    int targetLane = (int)((lanes >> (i * 3)) & 7u);
                    ushort b = vt[targetLane];
                    ushort result = (ushort)(a | b);
                    r.WriteAccumulator(i, (r.ReadAccumulator(i) & ~0xffffL) | unchecked((ushort)(result)));
                    registers[(c.Vd << 3) + i] = result;
                }
            }
        }
        private static void _ASM_VNOR(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            {
                ushort* registers = r.vector;
                ushort* vt = registers + (c.Vt << 3);
                if (c.Vd == c.Vt)
                {
                    ushort* snapshot = stackalloc ushort[8];
                    for (int lane = 0; lane < 8; lane++)
                        snapshot[lane] = vt[lane];
                    vt = snapshot;
                }
                int vsBase = c.Vs << 3;
                uint lanes = c.Flags2;
                for (int i = 0; i < 8; i++)
                {
                    ushort a = registers[vsBase + i];
                    int targetLane = (int)((lanes >> (i * 3)) & 7u);
                    ushort b = vt[targetLane];
                    ushort result = (ushort)~(a | b);
                    r.WriteAccumulator(i, (r.ReadAccumulator(i) & ~0xffffL) | unchecked((ushort)(result)));
                    registers[(c.Vd << 3) + i] = result;
                }
            }
        }
        private static void _ASM_VXOR(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            {
                ushort* registers = r.vector;
                ushort* vt = registers + (c.Vt << 3);
                if (c.Vd == c.Vt)
                {
                    ushort* snapshot = stackalloc ushort[8];
                    for (int lane = 0; lane < 8; lane++)
                        snapshot[lane] = vt[lane];
                    vt = snapshot;
                }
                int vsBase = c.Vs << 3;
                uint lanes = c.Flags2;
                for (int i = 0; i < 8; i++)
                {
                    ushort a = registers[vsBase + i];
                    int targetLane = (int)((lanes >> (i * 3)) & 7u);
                    ushort b = vt[targetLane];
                    ushort result = (ushort)(a ^ b);
                    r.WriteAccumulator(i, (r.ReadAccumulator(i) & ~0xffffL) | unchecked((ushort)(result)));
                    registers[(c.Vd << 3) + i] = result;
                }
            }
        }
        private static void _ASM_VNXOR(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            {
                ushort* registers = r.vector;
                ushort* vt = registers + (c.Vt << 3);
                if (c.Vd == c.Vt)
                {
                    ushort* snapshot = stackalloc ushort[8];
                    for (int lane = 0; lane < 8; lane++)
                        snapshot[lane] = vt[lane];
                    vt = snapshot;
                }
                int vsBase = c.Vs << 3;
                uint lanes = c.Flags2;
                for (int i = 0; i < 8; i++)
                {
                    ushort a = registers[vsBase + i];
                    int targetLane = (int)((lanes >> (i * 3)) & 7u);
                    ushort b = vt[targetLane];
                    ushort result = (ushort)~(a ^ b);
                    r.WriteAccumulator(i, (r.ReadAccumulator(i) & ~0xffffL) | unchecked((ushort)(result)));
                    registers[(c.Vd << 3) + i] = result;
                }
            }
        }

        private static void _ASM_VADD(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            {
                ushort* registers = r.vector;
                ushort* vt = registers + (c.Vt << 3);
                if (c.Vd == c.Vt)
                {
                    ushort* snapshot = stackalloc ushort[8];
                    for (int lane = 0; lane < 8; lane++)
                        snapshot[lane] = vt[lane];
                    vt = snapshot;
                }
                int vsBase = c.Vs << 3;
                uint lanes = c.Flags2;
                for (int i = 0; i < 8; i++)
                {
                    ushort a = registers[vsBase + i];
                    int targetLane = (int)((lanes >> (i * 3)) & 7u);
                    ushort b = vt[targetLane];
                    int sum = (short)a + (short)b + ((r.State->Vco >> i) & 1);
                    r.WriteAccumulator(i, (r.ReadAccumulator(i) & ~0xffffL) | unchecked((ushort)sum));
                    registers[((int)(c.Vd) << 3) + (int)(i)] = (ushort)((ushort)(short)Math.Clamp((long)(sum), (long)short.MinValue, (long)short.MaxValue));
                }
                r.State->Vco = 0;
            }
        }
        private static void _ASM_VSUB(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            {
                ushort* registers = r.vector;
                ushort* vt = registers + (c.Vt << 3);
                if (c.Vd == c.Vt)
                {
                    ushort* snapshot = stackalloc ushort[8];
                    for (int lane = 0; lane < 8; lane++)
                        snapshot[lane] = vt[lane];
                    vt = snapshot;
                }
                int vsBase = c.Vs << 3;
                uint lanes = c.Flags2;
                for (int i = 0; i < 8; i++)
                {
                    ushort a = registers[vsBase + i];
                    int targetLane = (int)((lanes >> (i * 3)) & 7u);
                    ushort b = vt[targetLane];
                    int result = (short)a - (short)b - ((r.State->Vco >> i) & 1);
                    r.WriteAccumulator(i, (r.ReadAccumulator(i) & ~0xffffL) | unchecked((ushort)result));
                    registers[((int)(c.Vd) << 3) + (int)(i)] = (ushort)((ushort)(short)Math.Clamp((long)(result), (long)short.MinValue, (long)short.MaxValue));
                }
                r.State->Vco = 0;
            }
        }
        private static void _ASM_VADDC(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            {
                ushort* registers = r.vector;
                ushort* vt = registers + (c.Vt << 3);
                if (c.Vd == c.Vt)
                {
                    ushort* snapshot = stackalloc ushort[8];
                    for (int lane = 0; lane < 8; lane++)
                        snapshot[lane] = vt[lane];
                    vt = snapshot;
                }
                int vsBase = c.Vs << 3;
                uint lanes = c.Flags2;
                ushort flags = 0;
                for (int i = 0; i < 8; i++)
                {
                    ushort a = registers[vsBase + i];
                    int targetLane = (int)((lanes >> (i * 3)) & 7u);
                    ushort b = vt[targetLane];
                    uint result = (uint)a + b;
                    if (result > 0xffff) flags |= (ushort)(1 << i);
                    r.WriteAccumulator(i, (r.ReadAccumulator(i) & ~0xffffL) | unchecked((ushort)result));
                    registers[((int)(c.Vd) << 3) + (int)(i)] = (ushort)(result);
                }
                r.State->Vco = flags;
            }
        }
        private static void _ASM_VSUBC(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            {
                ushort* registers = r.vector;
                ushort* vt = registers + (c.Vt << 3);
                if (c.Vd == c.Vt)
                {
                    ushort* snapshot = stackalloc ushort[8];
                    for (int lane = 0; lane < 8; lane++)
                        snapshot[lane] = vt[lane];
                    vt = snapshot;
                }
                int vsBase = c.Vs << 3;
                uint lanes = c.Flags2;
                ushort flags = 0;
                for (int i = 0; i < 8; i++)
                {
                    ushort a = registers[vsBase + i];
                    int targetLane = (int)((lanes >> (i * 3)) & 7u);
                    ushort b = vt[targetLane];
                    int difference = a - b;
                    if (difference < 0) flags |= (ushort)(1 << i);
                    if (difference != 0) flags |= (ushort)(1 << (i + 8));
                    r.WriteAccumulator(i, (r.ReadAccumulator(i) & ~0xffffL) | unchecked((ushort)difference));
                    registers[((int)(c.Vd) << 3) + (int)(i)] = (ushort)((ushort)difference);
                }
                r.State->Vco = flags;
            }
        }
        private static void _ASM_VABS(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            {
                ushort* registers = r.vector;
                ushort* vt = registers + (c.Vt << 3);
                if (c.Vd == c.Vt)
                {
                    ushort* snapshot = stackalloc ushort[8];
                    for (int lane = 0; lane < 8; lane++)
                        snapshot[lane] = vt[lane];
                    vt = snapshot;
                }
                int vsBase = c.Vs << 3;
                uint lanes = c.Flags2;
                for (int i = 0; i < 8; i++)
                {
                    ushort a = registers[vsBase + i];
                    int targetLane = (int)((lanes >> (i * 3)) & 7u);
                    ushort b = vt[targetLane];
                    int result = (short)a == 0 ? 0 : (short)a < 0 ? -(short)b : (short)b;
                    r.WriteAccumulator(i, (r.ReadAccumulator(i) & ~0xffffL) | unchecked((ushort)result));
                    registers[((int)(c.Vd) << 3) + (int)(i)] = (ushort)((ushort)(short)Math.Clamp((long)(result), (long)short.MinValue, (long)short.MaxValue));
                }
            }
        }

        private static void _ASM_VLT(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            {
                ushort* registers = r.vector;
                ushort* vt = registers + (c.Vt << 3);
                if (c.Vd == c.Vt)
                {
                    ushort* snapshot = stackalloc ushort[8];
                    for (int lane = 0; lane < 8; lane++)
                        snapshot[lane] = vt[lane];
                    vt = snapshot;
                }
                int vsBase = c.Vs << 3;
                uint lanes = c.Flags2;
                ushort flags = 0;
                for (int i = 0; i < 8; i++)
                {
                    ushort a = registers[vsBase + i];
                    int targetLane = (int)((lanes >> (i * 3)) & 7u);
                    ushort b = vt[targetLane];
                    bool select = (short)a < (short)b ||
                        (a == b && (r.State->Vco & (0x101 << i)) == (0x101 << i));
                    if (select) flags |= (ushort)(1 << i);
                    ushort result = select ? a : b;
                    r.WriteAccumulator(i, (r.ReadAccumulator(i) & ~0xffffL) | unchecked((ushort)result));
                    registers[((int)(c.Vd) << 3) + (int)(i)] = (ushort)(result);
                }
                r.State->Vcc = flags;
                r.State->Vco = 0;
            }
        }
        private static void _ASM_VEQ(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            {
                ushort* registers = r.vector;
                ushort* vt = registers + (c.Vt << 3);
                if (c.Vd == c.Vt)
                {
                    ushort* snapshot = stackalloc ushort[8];
                    for (int lane = 0; lane < 8; lane++)
                        snapshot[lane] = vt[lane];
                    vt = snapshot;
                }
                int vsBase = c.Vs << 3;
                uint lanes = c.Flags2;
                ushort flags = 0;
                for (int i = 0; i < 8; i++)
                {
                    ushort a = registers[vsBase + i];
                    int targetLane = (int)((lanes >> (i * 3)) & 7u);
                    ushort b = vt[targetLane];
                    if (a == b && (r.State->Vco & (1 << (i + 8))) == 0) flags |= (ushort)(1 << i);
                    r.WriteAccumulator(i, (r.ReadAccumulator(i) & ~0xffffL) | unchecked((ushort)b));
                    registers[((int)(c.Vd) << 3) + (int)(i)] = (ushort)(b);
                }
                r.State->Vcc = flags;
                r.State->Vco = 0;
            }
        }
        private static void _ASM_VNE(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            {
                ushort* registers = r.vector;
                ushort* vt = registers + (c.Vt << 3);
                if (c.Vd == c.Vt)
                {
                    ushort* snapshot = stackalloc ushort[8];
                    for (int lane = 0; lane < 8; lane++)
                        snapshot[lane] = vt[lane];
                    vt = snapshot;
                }
                int vsBase = c.Vs << 3;
                uint lanes = c.Flags2;
                ushort flags = 0;
                for (int i = 0; i < 8; i++)
                {
                    ushort a = registers[vsBase + i];
                    int targetLane = (int)((lanes >> (i * 3)) & 7u);
                    ushort b = vt[targetLane];
                    bool select = a != b || (r.State->Vco & (1 << (i + 8))) != 0;
                    if (select) flags |= (ushort)(1 << i);
                    ushort value = select ? a : b;
                    r.WriteAccumulator(i, (r.ReadAccumulator(i) & ~0xffffL) | unchecked((ushort)(value)));
                    registers[(c.Vd << 3) + i] = value;
                }
                r.State->Vcc = flags;
                r.State->Vco = 0;
            }
        }
        private static void _ASM_VGE(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            {
                ushort* registers = r.vector;
                ushort* vt = registers + (c.Vt << 3);
                if (c.Vd == c.Vt)
                {
                    ushort* snapshot = stackalloc ushort[8];
                    for (int lane = 0; lane < 8; lane++)
                        snapshot[lane] = vt[lane];
                    vt = snapshot;
                }
                int vsBase = c.Vs << 3;
                uint lanes = c.Flags2;
                ushort flags = 0;
                for (int i = 0; i < 8; i++)
                {
                    ushort a = registers[vsBase + i];
                    int targetLane = (int)((lanes >> (i * 3)) & 7u);
                    ushort b = vt[targetLane];
                    bool select = (short)a > (short)b ||
                        (a == b && (r.State->Vco & (0x101 << i)) != (0x101 << i));
                    if (select) flags |= (ushort)(1 << i);
                    ushort result = select ? a : b;
                    r.WriteAccumulator(i, (r.ReadAccumulator(i) & ~0xffffL) | unchecked((ushort)result));
                    registers[((int)(c.Vd) << 3) + (int)(i)] = (ushort)(result);
                }
                r.State->Vcc = flags;
                r.State->Vco = 0;
            }
        }
        private static void _ASM_VMRG(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            {
                ushort* registers = r.vector;
                ushort* vt = registers + (c.Vt << 3);
                if (c.Vd == c.Vt)
                {
                    ushort* snapshot = stackalloc ushort[8];
                    for (int lane = 0; lane < 8; lane++)
                        snapshot[lane] = vt[lane];
                    vt = snapshot;
                }
                int vsBase = c.Vs << 3;
                uint lanes = c.Flags2;
                for (int i = 0; i < 8; i++)
                {
                    ushort a = registers[vsBase + i];
                    int targetLane = (int)((lanes >> (i * 3)) & 7u);
                    ushort b = vt[targetLane];
                    ushort value = (r.State->Vcc & (1 << i)) != 0 ? a : b;
                    r.WriteAccumulator(i, (r.ReadAccumulator(i) & ~0xffffL) | unchecked((ushort)value));
                    registers[((int)(c.Vd) << 3) + (int)(i)] = (ushort)(value);
                }
                r.State->Vco = 0;
            }
        }
        private static void _ASM_VCH(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            {
                ushort* registers = r.vector;
                ushort* vt = registers + (c.Vt << 3);
                if (c.Vd == c.Vt)
                {
                    ushort* snapshot = stackalloc ushort[8];
                    for (int lane = 0; lane < 8; lane++)
                        snapshot[lane] = vt[lane];
                    vt = snapshot;
                }
                int vsBase = c.Vs << 3;
                uint lanes = c.Flags2;
                ushort carry = 0, flags = 0;
                byte extension = 0;
                for (int i = 0; i < 8; i++)
                {
                    ushort a = registers[vsBase + i];
                    int targetLane = (int)((lanes >> (i * 3)) & 7u);
                    ushort b = vt[targetLane];
                    int left = (short)a, right = (short)b;
                    bool sign = (left ^ right) < 0;
                    int value = sign ? left + right : left - right;
                    if (sign)
                    {
                        carry |= (ushort)(1 << i);
                        if (value != 0 && value != -1) carry |= (ushort)(1 << (i + 8));
                        if (value <= 0) flags |= (ushort)(1 << i);
                        if (right < 0) flags |= (ushort)(1 << (i + 8));
                        if (value == -1) extension |= (byte)(1 << i);
                    }
                    else
                    {
                        if (value != 0) carry |= (ushort)(1 << (i + 8));
                        if (value >= 0) flags |= (ushort)(1 << (i + 8));
                        if (right < 0) flags |= (ushort)(1 << i);
                    }
                    // The high VCC bit selects VT for same-sign operands;
                    // the low bit selects -VT for opposite-sign operands.
                    bool clip = (flags & (1 << (sign ? i : i + 8))) != 0;
                    ushort result = clip ? (ushort)(sign ? -right : right) : a;
                    r.WriteAccumulator(i, (r.ReadAccumulator(i) & ~0xffffL) | unchecked((ushort)result));
                    registers[((int)(c.Vd) << 3) + (int)(i)] = (ushort)(result);
                }
                r.State->Vco = carry;
                r.State->Vcc = flags;
                r.State->Vce = extension;
            }
        }
        private static void _ASM_VCL(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            {
                ushort* registers = r.vector;
                ushort* vt = registers + (c.Vt << 3);
                if (c.Vd == c.Vt)
                {
                    ushort* snapshot = stackalloc ushort[8];
                    for (int lane = 0; lane < 8; lane++)
                        snapshot[lane] = vt[lane];
                    vt = snapshot;
                }
                int vsBase = c.Vs << 3;
                uint lanes = c.Flags2;
                ushort flags = r.State->Vcc;
                for (int i = 0; i < 8; i++)
                {
                    ushort a = registers[vsBase + i];
                    int targetLane = (int)((lanes >> (i * 3)) & 7u);
                    ushort b = vt[targetLane];
                    bool negative = (r.State->Vco & (1 << i)) != 0;
                    bool equalHigh = (r.State->Vco & (1 << (i + 8))) == 0;
                    if (equalHigh)
                    {
                        if (negative)
                        {
                            ushort negativeB = unchecked((ushort)(-(int)b));
                            bool select = (r.State->Vce & (1 << i)) != 0 ? a <= negativeB : a == negativeB;
                            ushort bit = (ushort)(1 << i);
                            flags = (ushort)((flags & ~bit) | (select ? bit : 0));
                        }
                        else
                        {
                            ushort bit = (ushort)(1 << (i + 8));
                            flags = (ushort)((flags & ~bit) | (a >= b ? bit : 0));
                        }
                    }
                    bool clip = (flags & (1 << (negative ? i : i + 8))) != 0;
                    ushort result = clip ? unchecked((ushort)(negative ? -(int)b : b)) : a;
                    r.WriteAccumulator(i, (r.ReadAccumulator(i) & ~0xffffL) | unchecked((ushort)result));
                    registers[((int)(c.Vd) << 3) + (int)(i)] = (ushort)(result);
                }
                r.State->Vcc = flags;
                r.State->Vco = 0;
                r.State->Vce = 0;
            }
        }
        private static void _ASM_VCR(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            {
                ushort* registers = r.vector;
                ushort* vt = registers + (c.Vt << 3);
                if (c.Vd == c.Vt)
                {
                    ushort* snapshot = stackalloc ushort[8];
                    for (int lane = 0; lane < 8; lane++)
                        snapshot[lane] = vt[lane];
                    vt = snapshot;
                }
                int vsBase = c.Vs << 3;
                uint lanes = c.Flags2;
                ushort flags = 0;
                for (int i = 0; i < 8; i++)
                {
                    ushort a = registers[vsBase + i];
                    int targetLane = (int)((lanes >> (i * 3)) & 7u);
                    ushort b = vt[targetLane];
                    int left = (short)a, right = (short)b;
                    bool sign = (left ^ right) < 0;
                    bool low = sign ? left + right <= 0 : right < 0;
                    bool high = sign ? right < 0 : left - right >= 0;
                    if (low) flags |= (ushort)(1 << i);
                    if (high) flags |= (ushort)(1 << (i + 8));
                    ushort value = sign ? (low ? (ushort)~b : a) : (high ? b : a);
                    r.WriteAccumulator(i, (r.ReadAccumulator(i) & ~0xffffL) | unchecked((ushort)value));
                    registers[((int)(c.Vd) << 3) + (int)(i)] = (ushort)(value);
                }
                r.State->Vco = 0;
                r.State->Vcc = flags;
                r.State->Vce = 0;
            }
        }

        private static void _ASM_VSAR(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            for (int i = 0; i < 8; i++)
            {
                ushort value = c.Element switch
                {
                    8 => (ushort)(r.ReadAccumulator(i) >> 32),
                    9 => (ushort)(r.ReadAccumulator(i) >> 16),
                    10 => (ushort)(r.ReadAccumulator(i) >> 0),
                    _ => 0
                };
                r.vector[((int)(c.Vd) << 3) + (int)(i)] = (ushort)(value);
            }
        }

        // Multiply instructions retain the signed 48-bit accumulator, including
        // the low bits that are not visible in the destination register.
        private static void _ASM_VMULF(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            {
                ushort* registers = r.vector;
                ushort* vt = registers + (c.Vt << 3);
                if (c.Vd == c.Vt)
                {
                    ushort* snapshot = stackalloc ushort[8];
                    for (int lane = 0; lane < 8; lane++)
                        snapshot[lane] = vt[lane];
                    vt = snapshot;
                }
                int vsBase = c.Vs << 3;
                uint lanes = c.Flags2;
                for (int i = 0; i < 8; i++)
                {
                    ushort a = registers[vsBase + i];
                    int targetLane = (int)((lanes >> (i * 3)) & 7u);
                    ushort b = vt[targetLane];
                    long product = (long)(short)a * (short)b * 2 + 0x8000;
                    r.WriteAccumulator(i, (((long)(product)) << 16) >> 16);
                    registers[((int)(c.Vd) << 3) + (int)(i)] = (ushort)((ushort)(short)Math.Clamp((long)(product >> 16), (long)short.MinValue, (long)short.MaxValue));
                }
            }
        }
        private static void _ASM_VMULU(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            {
                ushort* registers = r.vector;
                ushort* vt = registers + (c.Vt << 3);
                if (c.Vd == c.Vt)
                {
                    ushort* snapshot = stackalloc ushort[8];
                    for (int lane = 0; lane < 8; lane++)
                        snapshot[lane] = vt[lane];
                    vt = snapshot;
                }
                int vsBase = c.Vs << 3;
                uint lanes = c.Flags2;
                for (int i = 0; i < 8; i++)
                {
                    ushort a = registers[vsBase + i];
                    int targetLane = (int)((lanes >> (i * 3)) & 7u);
                    ushort b = vt[targetLane];
                    long product = (long)(short)a * (short)b * 2 + 0x8000;
                    r.WriteAccumulator(i, (((long)(product)) << 16) >> 16);
                    registers[((int)(c.Vd) << 3) + (int)(i)] = (ushort)((ushort)Math.Clamp((long)(product >> 16), 0L, (long)ushort.MaxValue));
                }
            }
        }
        private static void _ASM_VMACF(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            {
                ushort* registers = r.vector;
                ushort* vt = registers + (c.Vt << 3);
                if (c.Vd == c.Vt)
                {
                    ushort* snapshot = stackalloc ushort[8];
                    for (int lane = 0; lane < 8; lane++)
                        snapshot[lane] = vt[lane];
                    vt = snapshot;
                }
                int vsBase = c.Vs << 3;
                uint lanes = c.Flags2;
                for (int i = 0; i < 8; i++)
                {
                    ushort a = registers[vsBase + i];
                    int targetLane = (int)((lanes >> (i * 3)) & 7u);
                    ushort b = vt[targetLane];
                    r.WriteAccumulator(i, (((long)(r.ReadAccumulator(i) + (long)(short)a * (short)b * 2)) << 16) >> 16);
                    registers[((int)(c.Vd) << 3) + (int)(i)] = (ushort)((ushort)(short)Math.Clamp((long)(r.ReadAccumulator(i) >> 16), (long)short.MinValue, (long)short.MaxValue));
                }
            }
        }
        private static void _ASM_VMACU(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            {
                ushort* registers = r.vector;
                ushort* vt = registers + (c.Vt << 3);
                if (c.Vd == c.Vt)
                {
                    ushort* snapshot = stackalloc ushort[8];
                    for (int lane = 0; lane < 8; lane++)
                        snapshot[lane] = vt[lane];
                    vt = snapshot;
                }
                int vsBase = c.Vs << 3;
                uint lanes = c.Flags2;
                for (int i = 0; i < 8; i++)
                {
                    ushort a = registers[vsBase + i];
                    int targetLane = (int)((lanes >> (i * 3)) & 7u);
                    ushort b = vt[targetLane];
                    r.WriteAccumulator(i, (((long)(r.ReadAccumulator(i) + (long)(short)a * (short)b * 2)) << 16) >> 16);
                    registers[((int)(c.Vd) << 3) + (int)(i)] = (ushort)((ushort)Math.Clamp((long)(r.ReadAccumulator(i) >> 16), 0L, (long)ushort.MaxValue));
                }
            }
        }
        private static void _ASM_VMUDL(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            {
                ushort* registers = r.vector;
                ushort* vt = registers + (c.Vt << 3);
                if (c.Vd == c.Vt)
                {
                    ushort* snapshot = stackalloc ushort[8];
                    for (int lane = 0; lane < 8; lane++)
                        snapshot[lane] = vt[lane];
                    vt = snapshot;
                }
                int vsBase = c.Vs << 3;
                uint lanes = c.Flags2;
                for (int i = 0; i < 8; i++)
                {
                    ushort a = registers[vsBase + i];
                    int targetLane = (int)((lanes >> (i * 3)) & 7u);
                    ushort b = vt[targetLane];
                    r.WriteAccumulator(i, (((long)((uint)a * b >> 16)) << 16) >> 16);
                    registers[((int)(c.Vd) << 3) + (int)(i)] = (ushort)((ushort)(r.ReadAccumulator(i) >> 0));
                }
            }
        }
        private static void _ASM_VMUDM(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            {
                ushort* registers = r.vector;
                ushort* vt = registers + (c.Vt << 3);
                if (c.Vd == c.Vt)
                {
                    ushort* snapshot = stackalloc ushort[8];
                    for (int lane = 0; lane < 8; lane++)
                        snapshot[lane] = vt[lane];
                    vt = snapshot;
                }
                int vsBase = c.Vs << 3;
                uint lanes = c.Flags2;
                for (int i = 0; i < 8; i++)
                {
                    ushort a = registers[vsBase + i];
                    int targetLane = (int)((lanes >> (i * 3)) & 7u);
                    ushort b = vt[targetLane];
                    r.WriteAccumulator(i, (((long)((long)(short)a * b)) << 16) >> 16);
                    registers[((int)(c.Vd) << 3) + (int)(i)] = (ushort)((ushort)(r.ReadAccumulator(i) >> 16));
                }
            }
        }
        private static void _ASM_VMUDN(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            {
                ushort* registers = r.vector;
                ushort* vt = registers + (c.Vt << 3);
                if (c.Vd == c.Vt)
                {
                    ushort* snapshot = stackalloc ushort[8];
                    for (int lane = 0; lane < 8; lane++)
                        snapshot[lane] = vt[lane];
                    vt = snapshot;
                }
                int vsBase = c.Vs << 3;
                uint lanes = c.Flags2;
                for (int i = 0; i < 8; i++)
                {
                    ushort a = registers[vsBase + i];
                    int targetLane = (int)((lanes >> (i * 3)) & 7u);
                    ushort b = vt[targetLane];
                    r.WriteAccumulator(i, (((long)((long)a * (short)b)) << 16) >> 16);
                    registers[((int)(c.Vd) << 3) + (int)(i)] = (ushort)((ushort)(r.ReadAccumulator(i) >> 0));
                }
            }
        }
        private static void _ASM_VMUDH(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            {
                ushort* registers = r.vector;
                ushort* vt = registers + (c.Vt << 3);
                if (c.Vd == c.Vt)
                {
                    ushort* snapshot = stackalloc ushort[8];
                    for (int lane = 0; lane < 8; lane++)
                        snapshot[lane] = vt[lane];
                    vt = snapshot;
                }
                int vsBase = c.Vs << 3;
                uint lanes = c.Flags2;
                for (int i = 0; i < 8; i++)
                {
                    ushort a = registers[vsBase + i];
                    int targetLane = (int)((lanes >> (i * 3)) & 7u);
                    ushort b = vt[targetLane];
                    r.WriteAccumulator(i, (((long)((long)(short)a * (short)b << 16)) << 16) >> 16);
                    registers[((int)(c.Vd) << 3) + (int)(i)] = (ushort)((ushort)(short)Math.Clamp((long)(r.ReadAccumulator(i) >> 16), (long)short.MinValue, (long)short.MaxValue));
                }
            }
        }
        private static void _ASM_VMADL(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            {
                ushort* registers = r.vector;
                ushort* vt = registers + (c.Vt << 3);
                if (c.Vd == c.Vt)
                {
                    ushort* snapshot = stackalloc ushort[8];
                    for (int lane = 0; lane < 8; lane++)
                        snapshot[lane] = vt[lane];
                    vt = snapshot;
                }
                int vsBase = c.Vs << 3;
                uint lanes = c.Flags2;
                for (int i = 0; i < 8; i++)
                {
                    ushort a = registers[vsBase + i];
                    int targetLane = (int)((lanes >> (i * 3)) & 7u);
                    ushort b = vt[targetLane];
                    r.WriteAccumulator(i, (((long)(r.ReadAccumulator(i) + ((uint)a * b >> 16))) << 16) >> 16);
                    long upper = r.ReadAccumulator(i) >> 16;
                    registers[(c.Vd << 3) + i] = upper > short.MaxValue ? ushort.MaxValue :
                        upper < short.MinValue ? (ushort)0 : (ushort)r.ReadAccumulator(i);
                }
            }
        }
        private static void _ASM_VMADM(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            {
                ushort* registers = r.vector;
                ushort* vt = registers + (c.Vt << 3);
                if (c.Vd == c.Vt)
                {
                    ushort* snapshot = stackalloc ushort[8];
                    for (int lane = 0; lane < 8; lane++)
                        snapshot[lane] = vt[lane];
                    vt = snapshot;
                }
                int vsBase = c.Vs << 3;
                uint lanes = c.Flags2;
                for (int i = 0; i < 8; i++)
                {
                    ushort a = registers[vsBase + i];
                    int targetLane = (int)((lanes >> (i * 3)) & 7u);
                    ushort b = vt[targetLane];
                    r.WriteAccumulator(i, (((long)(r.ReadAccumulator(i) + (long)(short)a * b)) << 16) >> 16);
                    registers[((int)(c.Vd) << 3) + (int)(i)] = (ushort)((ushort)(short)Math.Clamp((long)(r.ReadAccumulator(i) >> 16), (long)short.MinValue, (long)short.MaxValue));
                }
            }
        }
        private static void _ASM_VMADN(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            {
                ushort* registers = r.vector;
                ushort* vt = registers + (c.Vt << 3);
                if (c.Vd == c.Vt)
                {
                    ushort* snapshot = stackalloc ushort[8];
                    for (int lane = 0; lane < 8; lane++)
                        snapshot[lane] = vt[lane];
                    vt = snapshot;
                }
                int vsBase = c.Vs << 3;
                uint lanes = c.Flags2;
                for (int i = 0; i < 8; i++)
                {
                    ushort a = registers[vsBase + i];
                    int targetLane = (int)((lanes >> (i * 3)) & 7u);
                    ushort b = vt[targetLane];
                    r.WriteAccumulator(i, (((long)(r.ReadAccumulator(i) + (long)a * (short)b)) << 16) >> 16);
                    long upper = r.ReadAccumulator(i) >> 16;
                    registers[(c.Vd << 3) + i] = upper > short.MaxValue ? ushort.MaxValue :
                        upper < short.MinValue ? (ushort)0 : (ushort)r.ReadAccumulator(i);
                }
            }
        }
        private static void _ASM_VMADH(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            {
                ushort* registers = r.vector;
                ushort* vt = registers + (c.Vt << 3);
                if (c.Vd == c.Vt)
                {
                    ushort* snapshot = stackalloc ushort[8];
                    for (int lane = 0; lane < 8; lane++)
                        snapshot[lane] = vt[lane];
                    vt = snapshot;
                }
                int vsBase = c.Vs << 3;
                uint lanes = c.Flags2;
                for (int i = 0; i < 8; i++)
                {
                    ushort a = registers[vsBase + i];
                    int targetLane = (int)((lanes >> (i * 3)) & 7u);
                    ushort b = vt[targetLane];
                    r.WriteAccumulator(i, (((long)(r.ReadAccumulator(i) + ((long)(short)a * (short)b << 16))) << 16) >> 16);
                    registers[((int)(c.Vd) << 3) + (int)(i)] = (ushort)((ushort)(short)Math.Clamp((long)(r.ReadAccumulator(i) >> 16), (long)short.MinValue, (long)short.MaxValue));
                }
            }
        }

        private static void _ASM_VMULQ(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            {
                ushort* registers = r.vector;
                ushort* vt = registers + (c.Vt << 3);
                if (c.Vd == c.Vt)
                {
                    ushort* snapshot = stackalloc ushort[8];
                    for (int lane = 0; lane < 8; lane++)
                        snapshot[lane] = vt[lane];
                    vt = snapshot;
                }
                int vsBase = c.Vs << 3;
                uint lanes = c.Flags2;
                for (int i = 0; i < 8; i++)
                {
                    ushort a = registers[vsBase + i];
                    int targetLane = (int)((lanes >> (i * 3)) & 7u);
                    ushort b = vt[targetLane];
                    long value = (long)(short)a * (short)b;
                    if (value < 0) value += 31;
                    r.WriteAccumulator(i, (((long)(value << 16)) << 16) >> 16);
                    registers[((int)(c.Vd) << 3) + (int)(i)] = (ushort)((ushort)((short)Math.Clamp((long)(value >> 1), (long)short.MinValue, (long)short.MaxValue) & ~15));
                }
            }
        }
        private static void _ASM_VMACQ(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            for (int i = 0; i < 8; i++)
            {
                long value = r.ReadAccumulator(i);
                if ((value & 0x200000L) == 0 && (value >> 21) != 0)
                    value += value < 0 ? 0x200000L : -0x200000L;
                r.WriteAccumulator(i, (((long)(value)) << 16) >> 16);
                r.vector[((int)(c.Vd) << 3) + (int)(i)] = (ushort)((ushort)((short)Math.Clamp((long)(value >> 17), (long)short.MinValue, (long)short.MaxValue) & ~15));
            }
        }
        private static void _ASM_VRNDP(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            {
                ushort* registers = r.vector;
                ushort* vt = registers + (c.Vt << 3);
                if (c.Vd == c.Vt)
                {
                    ushort* snapshot = stackalloc ushort[8];
                    for (int lane = 0; lane < 8; lane++)
                        snapshot[lane] = vt[lane];
                    vt = snapshot;
                }
                uint lanes = c.Flags2;
                for (int i = 0; i < 8; i++)
                {
                    int targetLane = (int)((lanes >> (i * 3)) & 7u);
                    ushort b = vt[targetLane];
                    long value = r.ReadAccumulator(i);
                    if (value >= 0) value += (long)(short)b << (c.Element & 1) * 16;
                    r.WriteAccumulator(i, (((long)(value)) << 16) >> 16);
                    registers[((int)(c.Vd) << 3) + (int)(i)] = (ushort)((ushort)(short)Math.Clamp((long)(r.ReadAccumulator(i) >> 16), (long)short.MinValue, (long)short.MaxValue));
                }
            }
        }
        private static void _ASM_VRNDN(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            {
                ushort* registers = r.vector;
                ushort* vt = registers + (c.Vt << 3);
                if (c.Vd == c.Vt)
                {
                    ushort* snapshot = stackalloc ushort[8];
                    for (int lane = 0; lane < 8; lane++)
                        snapshot[lane] = vt[lane];
                    vt = snapshot;
                }
                uint lanes = c.Flags2;
                for (int i = 0; i < 8; i++)
                {
                    int targetLane = (int)((lanes >> (i * 3)) & 7u);
                    ushort b = vt[targetLane];
                    long value = r.ReadAccumulator(i);
                    if (value < 0) value += (long)(short)b << (c.Element & 1) * 16;
                    r.WriteAccumulator(i, (((long)(value)) << 16) >> 16);
                    registers[((int)(c.Vd) << 3) + (int)(i)] = (ushort)((ushort)(short)Math.Clamp((long)(r.ReadAccumulator(i) >> 16), (long)short.MinValue, (long)short.MaxValue));
                }
            }
        }

        private static void _ASM_VMOV(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            int element = c.Element;
            int lane = c.Vs & 7;
            int sourceBase = c.Vt << 3;
            for (int i = 0; i < 8; i++)
            {
                int sourceLane = element < 2 ? i :
                    element < 4 ? (i & 6) | (element & 1) :
                    element < 8 ? (i & 4) | (element & 3) : element & 7;
                ushort value = r.vector[sourceBase + sourceLane];
                r.WriteAccumulator(i, (r.ReadAccumulator(i) & ~0xffffL) | value);
            }
            int selectedLane = element < 2 ? lane :
                element < 4 ? (lane & 6) | (element & 1) :
                element < 8 ? (lane & 4) | (element & 3) : element & 7;
            r.vector[(c.Vd << 3) + lane] = r.vector[sourceBase + selectedLane];
        }
        private static void _ASM_VNOP(RSP r, ref RSPAssembly.ICacheEntry c)
        {
        }

        private static void _ASM_VRCP(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            int destination = (c.Vd << 3) + (c.Vs & 7);
            int lane = c.Vs & 7;
            int element = c.Element;
            int sourceLane = element < 2 ? lane :
                element < 4 ? (lane & 6) | (element & 1) :
                element < 8 ? (lane & 4) | (element & 3) : element & 7;
            int value = r.vector[(c.Vt << 3) + sourceLane];
            
            value = (short)value;
            if (value == 0)
            {
                r.State->DividerResult = int.MaxValue;
            }
            else
            {
                double divisor = Math.Abs((double)value);
                long result = (long)((double)(1L << 31) / divisor);
                if (result > int.MaxValue)
                    result = int.MaxValue;
                r.State->DividerResult = value < 0 ? ~(int)result : (int)result;
                if (value == -32768) r.State->DividerResult = unchecked((int)0xffff0000);
            }
            r.State->DividerHigh = 0;
            r.vector[destination] = (ushort)r.State->DividerResult;
        }
        private static void _ASM_VRCPH(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            int lane = c.Vs & 7;
            int element = c.Element;
            int sourceLane = element < 2 ? lane :
                element < 4 ? (lane & 6) | (element & 1) :
                element < 8 ? (lane & 4) | (element & 3) : element & 7;
            r.State->DividerInput = (short)r.vector[(c.Vt << 3) + sourceLane] << 16;
            r.State->DividerHigh = 1;
            r.vector[(c.Vd << 3) + lane] = (ushort)(r.State->DividerResult >> 16);
        }
        private static void _ASM_VRCPL(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            int destination = (c.Vd << 3) + (c.Vs & 7);
            int lane = c.Vs & 7;
            int element = c.Element;
            int sourceLane = element < 2 ? lane :
                element < 4 ? (lane & 6) | (element & 1) :
                element < 8 ? (lane & 4) | (element & 3) : element & 7;
            int value = r.vector[(c.Vt << 3) + sourceLane];
            value = (r.State->DividerHigh != 0) ? (r.State->DividerInput | (value & 0xffff)) : (short)value;
            
            if (value == 0)
            {
                r.State->DividerResult = int.MaxValue;
            }
            else
            {
                double divisor = Math.Abs((double)value);
                long result = (long)((double)(1L << 31) / divisor);
                if (result > int.MaxValue)
                    result = int.MaxValue;
                r.State->DividerResult = value < 0 ? ~(int)result : (int)result;
                if (value == -32768) r.State->DividerResult = unchecked((int)0xffff0000);
            }
            r.State->DividerHigh = 0;
            r.vector[destination] = (ushort)r.State->DividerResult;
        }
        private static void _ASM_VRSQ(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            int destination = (c.Vd << 3) + (c.Vs & 7);
            int lane = c.Vs & 7;
            int element = c.Element;
            int sourceLane = element < 2 ? lane :
                element < 4 ? (lane & 6) | (element & 1) :
                element < 8 ? (lane & 4) | (element & 3) : element & 7;
            int value = r.vector[(c.Vt << 3) + sourceLane];
            
            value = (short)value;
            if (value == 0)
            {
                r.State->DividerResult = int.MaxValue;
            }
            else
            {
                double divisor = Math.Sqrt(Math.Abs((double)value));
                long result = (long)((double)(1L << 31) / divisor);
                if (result > int.MaxValue)
                    result = int.MaxValue;
                r.State->DividerResult = value < 0 ? ~(int)result : (int)result;
                
            }
            r.State->DividerHigh = 0;
            r.vector[destination] = (ushort)r.State->DividerResult;
        }
        private static void _ASM_VRSQH(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            int lane = c.Vs & 7;
            int element = c.Element;
            int sourceLane = element < 2 ? lane :
                element < 4 ? (lane & 6) | (element & 1) :
                element < 8 ? (lane & 4) | (element & 3) : element & 7;
            r.State->DividerInput = (short)r.vector[(c.Vt << 3) + sourceLane] << 16;
            r.State->DividerHigh = 1;
            r.vector[(c.Vd << 3) + lane] = (ushort)(r.State->DividerResult >> 16);
        }
        private static void _ASM_VRSQL(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            int destination = (c.Vd << 3) + (c.Vs & 7);
            int lane = c.Vs & 7;
            int element = c.Element;
            int sourceLane = element < 2 ? lane :
                element < 4 ? (lane & 6) | (element & 1) :
                element < 8 ? (lane & 4) | (element & 3) : element & 7;
            int value = r.vector[(c.Vt << 3) + sourceLane];
            value = (r.State->DividerHigh != 0) ? (r.State->DividerInput | (value & 0xffff)) : (short)value;
            
            if (value == 0)
            {
                r.State->DividerResult = int.MaxValue;
            }
            else
            {
                double divisor = Math.Sqrt(Math.Abs((double)value));
                long result = (long)((double)(1L << 31) / divisor);
                if (result > int.MaxValue)
                    result = int.MaxValue;
                r.State->DividerResult = value < 0 ? ~(int)result : (int)result;
                
            }
            r.State->DividerHigh = 0;
            r.vector[destination] = (ushort)r.State->DividerResult;
        }
    }
}
