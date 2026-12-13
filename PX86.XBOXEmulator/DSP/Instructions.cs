using System.Runtime.CompilerServices;
using System.Numerics;
using ICacheEntry = PX86.DSP56300.ICacheEntry;
using static PX86.DSP56300;

namespace PX86.XBOXEmulator.DSP
{
    public sealed unsafe partial class DSP
    {
        private const long AccMask = 0x00FFFFFFFFFFFFFFL;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static long Signed56(long x) => (x << 8) >> 8;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool Condition(uint cc)
        {
            uint s = Reg[SR];
            bool c = (s & 1) != 0, v = (s & 2) != 0, z = (s & 4) != 0, n = (s & 8) != 0, u = (s & 16) != 0, e = (s & 32) != 0, l = (s & 64) != 0;
            return cc switch
            {
                0 => !c,
                1 => n == v,
                2 => !z,
                3 => !n,
                4 => !(z || (!u && !e)),
                5 => !e,
                6 => !l,
                7 => !z && n == v,
                8 => c,
                9 => n != v,
                10 => z,
                11 => n,
                12 => z || (!u && !e),
                13 => e,
                14 => l,
                15 => z || n != v,
                _ => false
            };
        }

        private int EndLoop()
        {
            if (runState.StackDepth < 2)
                return -2;
            Pop(out _, out uint sr);
            Pop(out uint la, out uint lc);
            Reg[SR] = (Reg[SR] & ~0x18000u) | (sr & 0x18000);
            Reg[LA] = la;
            Reg[LC] = lc;
            return 0;
        }

        // 24-bit address generation. M=$FFFFFF selects linear arithmetic. A zero M selects reverse-carry.
        private static uint Reverse24(uint x)
        {
            x = ((x & 0x55555555) << 1) | ((x >> 1) & 0x55555555);
            x = ((x & 0x33333333) << 2) | ((x >> 2) & 0x33333333);
            x = ((x & 0x0F0F0F0F) << 4) | ((x >> 4) & 0x0F0F0F0F);
            x = ((x & 0x00FF00FF) << 8) | ((x >> 8) & 0x00FF00FF);
            return ((x << 16) | (x >> 16)) >> 8;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private uint Offset(int r, uint address, long step)
        {
            uint m = R[M0 + r];
            if (m == 0xFFFFFF)
                return (uint)(address + step) & 0xFFFFFF;
            if (m == 0)
                return Reverse24((uint)(Reverse24(address) + Reverse24((uint)step & 0xFFFFFF)) & 0xFFFFFF);
            uint len = (m & 0xFFFF) + 1;
            uint span = BitOperations.RoundUpToPowerOf2(len);
            uint start = address & ~(span - 1);
            long pos = (long)address - start + step;
            if ((len & (len - 1)) == 0)
                pos &= len - 1;
            else if ((ulong)pos >= len)
            {
                // Most post-increments cross at most one modulo boundary.
                if (pos >= len && pos < 2L * len) pos -= len;
                else if (pos < 0 && pos >= -(long)len) pos += len;
                else
                {
                    pos %= len;
                    if (pos < 0) pos += len;
                }
            }
            return (start + (uint)pos) & 0xFFFFFF;
        }
        // effective-address field MMMRRR. Return 1 for immediate extension.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int Address(uint field, out uint address)
        {
            int r = (int)(field & 7);
            uint mode = field >> 3;
            uint old = Reg[R0 + r];
            address = old;
            switch (mode)
            {
                case 0:
                    Reg[R0 + r] = Offset(r, old, -Signed24(Reg[N0 + r]));
                    return 0;
                case 1:
                    Reg[R0 + r] = Offset(r, old, Signed24(Reg[N0 + r]));
                    return 0;
                case 2:
                    Reg[R0 + r] = Offset(r, old, -1);
                    return 0;
                case 3:
                    Reg[R0 + r] = Offset(r, old, 1);
                    return 0;
                case 4:
                    return 0;
                case 5:
                    address = Offset(r, old, Signed24(Reg[N0 + r]));
                    return 0;
                case 6:
                    if (r != 0 && r != 4)
                        return -2;
                    if (GlobalIndex == 0 || GlobalIndex - 1 >= p.Length)
                        return -2;
                    address = p[GlobalIndex - 1];
                    return r == 4 ? 1 : 0;
                case 7:
                    address = Reg[R0 + r] = Offset(r, old, -1);
                    return 0;
                default:
                    return -2;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long Round(long value)
        {
            int bits = (Reg[SR] & 0xC00) == 0x400 ? 25 : (Reg[SR] & 0xC00) == 0x800 ? 23 : 24;
            long unit = 1L << bits, half = unit >> 1, mask = unit - 1, low = value & mask;
            long high = value & ~mask;
            // RM selects two's-complement rather than convergent rounding.
            if (low > half || (low == half && ((Reg[SR] & 0x200000) != 0 || (high & unit) != 0)))
                high += unit;
            return high;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long Flags(long raw, bool carry, bool overflow, bool updateCarry = true, bool updateOverflow = true, int saturation = 0)
        {
            // SM is the guest-controlled arithmetic mode, not a PCM limiter.
            // Rounded instructions saturate to a rail with zero low word.
            if (saturation != 0 && (Reg[SR] & 0x100000) != 0)
            {
                long upper = saturation == 2 ? 0x7FFFFF000000L : 0x7FFFFFFFFFFFL;
                if (raw > 0x7FFFFFFFFFFFL) { raw = upper; overflow = true; }
                else if (raw < -0x800000000000L) { raw = -0x800000000000L; overflow = true; }
            }
            long value = Signed56(raw);
            uint flags = Reg[SR] & ~0x3Cu;
            if (updateCarry)
                flags = (flags & ~1u) | (carry ? 1u : 0u);
            if (updateOverflow)
                flags = (flags & ~2u) | (overflow ? 2u : 0u);
            if (overflow)
                flags |= 0x40;
            if (value == 0)
                flags |= 4;
            if (value < 0)
                flags |= 8;
            int bit = (Reg[SR] & 0xC00) == 0x400 ? 48 : (Reg[SR] & 0xC00) == 0x800 ? 46 : 47;
            long ext = value >> bit;
            if (ext != 0 && ext != -1)
                flags |= 32;
            if ((((value >> bit) ^ (value >> (bit - 1))) & 1) == 0)
                flags |= 16;
            Reg[SR] = flags;
            return raw;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long Data48(bool y) => Signed48(((ulong)R[y ? Y1 : X1] << 24) | R[y ? Y0 : X0]);

        private static readonly int[] ShiftRegisters = [0, 0, A1, B1, X0, Y0, X1, Y1];
        private static readonly int[] MultiplyRegisters = [X0, Y0, X1, Y1];
        private static readonly int[] ConstantRegisters = [Y1, X0, Y0, X1];
        private static readonly int[] FieldRegisters = [0, 0, A0, B0, X0, Y0, X1, Y1];
        private int LoopCount(ref ICacheEntry e, out uint count)
        {
            count = e.Reg0;
            if (e.Form == 1)
            {
                if (ReadRegister(e.Reg0, out count) < 0)
                    return -2;
            }
            if (e.Form is 2 or 3)
            {
                uint address = e.Reg0;
                if (e.Form == 3 && Address(e.Reg0, out address) != 0)
                    return -2;
                if (Read((int)e.Reg2, address, out count) < 0)
                    return -2;
            }
            count &= 0xFFFFFF;
            return 0;
        }

        private static int StartLoop(DSP d, ref ICacheEntry e, bool relative)
        {
            bool forever = e.Form == 4;
            uint count = d.Reg[LC];
            if (!forever && d.LoopCount(ref e, out count) < 0)
                return -2;

            uint last = relative ? (d.GlobalIndex - (uint)e.Width + e.Reg1) & 0xFFFFFF : e.Reg1;
            if (!forever && count == 0)
            {
                if ((d.Reg[SR] & 0x2000) == 0)
                {
                    d.runState.GlobalIndex = (last + 1) & 0xFFFFFF;
                    return 3;
                }
                count = 0x10000;
            }

            if (d.runState.StackDepth > 13)
            {
                d.LastError = $"DSP hardware loop stack overflow: SP={d.Reg[SP]:X6}, LA={d.Reg[LA]:X6}, LC={d.Reg[LC]:X6}.";
                return -2;
            }
            d.Push(d.Reg[LA], d.Reg[LC]);
            d.Push(d.GlobalIndex, d.Reg[SR]);
            d.Reg[LA] = last;
            d.Reg[LC] = count;
            d.Reg[SR] = (d.Reg[SR] & ~0x10000u) | 0x8000u | (forever ? 0x10000u : 0u);
            return 3;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static long Product(DSP d, ref ICacheEntry e)
        {
            if ((e.Form & 128) != 0)
            {
                long product = Signed24(d.R[(e.Reg0 >> 8) & 255]) * Signed24(d.R[(e.Reg0 >> 16) & 255]) * 2;
                return (e.Reg0 & 0x01000000) != 0 ? -product : product;
            }
            if (e.Form == 2)
                return MixedProduct(d, ref e, false);
            int shift = (int)e.Reg1;
            long v = shift is >= 1 and <= 23 ? Signed24(d.R[ConstantRegisters[e.Reg2 & 3]]) * (1L << (24 - shift)) : 0;
            return (e.Reg2 & 4) != 0 ? -v : v;
        }

        private static long ImmediateProduct(DSP d, ref ICacheEntry e)
        {
            long v = Signed24(d.R[MultiplyRegisters[e.Reg2 & 3]]) * Signed24(e.Reg1) * 2;
            return (e.Reg2 & 4) != 0 ? -v : v;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int MultiplyResult(DSP d, ref ICacheEntry e, long v, int saturation)
        {
            v = d.Flags(v, false, v > 0x007FFFFFFFFFFFFFL || v < -0x0080000000000000L, false, true, saturation);
            d.Accumulator((int)(e.Reg0 & 1), v);
            return e.Width;
        }

        private static int Shift(DSP d, ref ICacheEntry e, bool left, bool arithmetic)
        {
            int dest = (int)(e.Reg0 & 1), src = (e.Form & 128) != 0 ? dest : (int)e.Reg2;
            int count = (e.Form & 128) != 0 ? 1 : e.Form == 1 ? (int)e.Reg1 : (int)(d.R[ShiftRegisters[e.Reg1]] & (arithmetic ? 63u : 31u));
            long old = d.Accumulator(src);
            bool carry = false;
            if (arithmetic)
            {
                long v;
                bool overflow = false;
                if (left)
                {
                    Int128 wide = (Int128)old << count;
                    v = Signed56((long)wide);
                    overflow = wide > 0x007FFFFFFFFFFFFFL || wide < -0x0080000000000000L;
                    carry = count > 0 && count <= 56 && ((old >> (56 - count)) & 1) != 0;
                }
                else
                {
                    v = count >= 56 ? (old < 0 ? -1 : 0) : old >> count;
                    carry = count > 0 && ((old >> Math.Min(count - 1, 55)) & 1) != 0;
                }
                d.Flags(v, carry, overflow);
                d.Accumulator(dest, v);
            }
            else
            {
                uint mid = (uint)(old >> 24) & 0xFFFFFF;
                carry = count > 0 && count <= 24 && ((mid >> (left ? 24 - count : count - 1)) & 1) != 0;
                mid = count >= 24 ? 0 : (left ? mid << count : mid >> count) & 0xFFFFFF;
                d.Reg[SR] = (d.Reg[SR] & ~15u) | (carry ? 1u : 0u) | (mid == 0 ? 4u : 0u) | ((mid & 0x800000) != 0 ? 8u : 0u);
                d.Accumulator(dest, (old & ~0xFFFFFF000000L) | ((long)mid << 24));
            }
            return e.Width;
        }

        private static readonly uint[] PairFirst = [X0, Y0, X1, Y1, X0, Y0, X1, Y1, X1, Y1, X0, Y0, Y1, X0, Y0, X1];
        private static readonly uint[] PairSecond = [X0, Y0, X0, Y0, Y1, X0, Y0, X1, X1, Y1, X1, Y1, X0, Y0, X1, Y1];
        private static long MixedProduct(DSP d, ref ICacheEntry e, bool doublePrecision)
        {
            uint mode = e.Reg2 & 3;
            uint a = d.R[PairFirst[e.Reg1]], b = d.R[PairSecond[e.Reg1]];
            long first = doublePrecision ? mode == 3 ? a : Signed24(a) : mode == 0 ? Signed24(a) : a;
            long second = doublePrecision ? mode == 0 ? Signed24(b) : b : b;
            long product = first * second * 2;
            return (e.Reg2 & 4) != 0 ? -product : product;
        }

        // Parallel move sources are captured before the ALU executes. Commit the
        // move destinations only after the ALU completes successfully.
        private static readonly uint[] DualXRegisters = [X0, X1, A, B];
        private static readonly uint[] DualYRegisters = [Y0, Y1, A, B];

        private struct MoveOnly { }
        private struct WithAlu { }

        private static int _PAR_ADDRESS<T>(DSP d, ref ICacheEntry e) where T : struct
        {
            if (d.Address((e.Reg3 >> 8) & 31, out _) < 0)
                return -2;
            return (typeof(T) == typeof(MoveOnly) ? e.Width : ExecTable[e.Index](d, ref e));
        }

        private static int _PAR_IF<T>(DSP d, ref ICacheEntry e) where T : struct
        {
            uint savedCCR = d.Reg[SR] & 255;
            if (!d.Condition(e.Reg1 & 15))
                return e.Width;

            int clocks = (typeof(T) == typeof(MoveOnly) ? e.Width : ExecTable[e.Index](d, ref e));
            if (clocks >= 0)
                d.Reg[SR] = (d.Reg[SR] & ~255u) | savedCCR;
            return clocks;
        }

        private static int _PAR_IFU<T>(DSP d, ref ICacheEntry e) where T : struct
        {
            if (!d.Condition(e.Reg1 & 15))
                return e.Width;
            return (typeof(T) == typeof(MoveOnly) ? e.Width : ExecTable[e.Index](d, ref e));
        }

        private static int _PAR_IMMEDIATE<T>(DSP d, ref ICacheEntry e) where T : struct
        {
            uint value = e.Reg2;
            if (e.Reg1 is >= 4 and <= 7 or 14 or 15)
                value <<= 16;

            int clocks = (typeof(T) == typeof(MoveOnly) ? e.Width : ExecTable[e.Index](d, ref e));
            if (clocks >= 0)
            {
                if (d.WriteRegister(e.Reg1, value) < 0)
                    return -2;
            }
            return clocks;
        }

        private static int _PAR_LONG<T>(DSP d, ref ICacheEntry e) where T : struct
        {
            uint move = e.Reg1;
            uint register = ((move >> 9) & 4) | ((move >> 8) & 3);
            bool read = (move & 128) != 0;
            uint address = move & 63;
            if ((move & 64) != 0 && d.Address(address, out address) != 0)
                return -2;

            ulong value;
            if (read)
            {
                if (d.Read(0, address, out uint xValue) < 0 || d.Read(1, address, out uint yValue) < 0)
                    return -2;
                value = ((ulong)xValue << 24) | yValue;
            }
            else
                value = d.ReadLongRegister(register);

            int clocks = (typeof(T) == typeof(MoveOnly) ? e.Width : ExecTable[e.Index](d, ref e));
            if (clocks < 0)
                return clocks;

            if (read)
                d.WriteLongRegister(register, value);
            else if (d.Write(0, address, (uint)(value >> 24)) < 0 || d.Write(1, address, (uint)value & 0xFFFFFF) < 0)
                return -2;
            return clocks;
        }

        private static int _PAR_MEMORY<T>(DSP d, ref ICacheEntry e) where T : struct
        {
            int space = (int)((e.Reg3 >> 19) & 1);
            bool read = (e.Reg3 & 0x8000) != 0;
            uint address = e.Reg2;
            int addressResult = 0;
            if ((e.Reg3 & 0x4000) != 0)
            {
                addressResult = d.Address(e.Reg2, out address);
                if (addressResult < 0)
                    return addressResult;
            }

            uint value;
            if (read)
            {
                if (addressResult == 1)
                    value = address;
                else if (d.Read(space, address, out value) < 0)
                    return -2;
            }
            else
            {
                if (d.ReadRegister(e.Reg1, out value) < 0)
                    return -2;
            }

            int clocks = (typeof(T) == typeof(MoveOnly) ? e.Width : ExecTable[e.Index](d, ref e));
            if (clocks < 0)
                return clocks;

            if (read)
            {
                if (d.WriteRegister(e.Reg1, value) < 0)
                    return -2;
            }
            else if (d.Write(space, address, value) < 0)
                return -2;
            return clocks;
        }

        private static int _PAR_MEMORY_REGISTER<T>(DSP d, ref ICacheEntry e) where T : struct
        {
            uint move = e.Reg1;
            int space = (e.Form & 127) == 6 ? 0 : 1;
            uint register = space == 0 ? DualXRegisters[(move >> 10) & 3] : DualYRegisters[(move >> 8) & 3];
            uint accumulator = (uint)A + (space == 0 ? (move >> 9) & 1 : (move >> 11) & 1);
            uint secondRegister = (uint)(space == 0 ? Y0 : X0) + (space == 0 ? (move >> 8) & 1 : (move >> 10) & 1);
            if (d.ReadRegister(accumulator, out uint secondValue) < 0)
                return -2;
            bool read = (move & 128) != 0;

            int addressResult = d.Address(move & 63, out uint address);
            if (addressResult < 0)
                return addressResult;

            uint value;
            if (read)
            {
                if (addressResult == 1)
                    value = address;
                else if (d.Read(space, address, out value) < 0)
                    return -2;
            }
            else
            {
                if (d.ReadRegister(register, out value) < 0)
                    return -2;
            }

            int clocks = (typeof(T) == typeof(MoveOnly) ? e.Width : ExecTable[e.Index](d, ref e));
            if (clocks < 0)
                return clocks;

            if (read)
            {
                if (d.WriteRegister(register, value) < 0)
                    return -2;
            }
            else if (d.Write(space, address, value) < 0)
                return -2;
            if (d.WriteRegister(secondRegister, secondValue) < 0)
                return -2;
            return clocks;
        }

        private static int _PAR_REGISTER<T>(DSP d, ref ICacheEntry e) where T : struct
        {
            if (d.ReadRegister(e.Reg1, out uint value) < 0)
                return -2;
            int clocks = (typeof(T) == typeof(MoveOnly) ? e.Width : ExecTable[e.Index](d, ref e));
            if (clocks >= 0)
            {
                if (d.WriteRegister(e.Reg2, value) < 0)
                    return -2;
            }
            return clocks;
        }

        private static int _PAR_REGISTER_MEMORY<T>(DSP d, ref ICacheEntry e) where T : struct
        {
            int space = (e.Form & 127) == 8 ? 0 : 1;
            uint register = (uint)A + ((e.Reg1 >> 8) & 1);
            if (d.Address(e.Reg1 & 63, out uint address) != 0)
                return -2;

            if (d.ReadRegister(register, out uint value) < 0)
                return -2;
            uint secondValue = d.R[space == 0 ? X0 : Y0];
            int clocks = (typeof(T) == typeof(MoveOnly) ? e.Width : ExecTable[e.Index](d, ref e));
            if (clocks < 0)
                return clocks;

            if (d.Write(space, address, value) < 0)
                return -2;
            if (d.WriteRegister(register, secondValue) < 0)
                return -2;
            return clocks;
        }

        private static int _PAR_XY<T>(DSP d, ref ICacheEntry e) where T : struct
        {
            uint move = e.Reg1;
            uint xAddressRegister = move & 7;
            uint yAddressRegister = ((move >> 5) & 3) | ((xAddressRegister ^ 4) & 4);
            uint xMode = (move >> 3) & 3;
            uint yMode = (move >> 12) & 3;
            uint xRegister = DualXRegisters[(move >> 10) & 3];
            uint yRegister = DualYRegisters[(move >> 8) & 3];
            bool xRead = (move & 128) != 0;
            bool yRead = (move & 0x4000) != 0;

            if (d.Address(((xMode == 0 ? 4 : xMode) << 3) | xAddressRegister, out uint xAddress) != 0 ||
                d.Address(((yMode == 0 ? 4 : yMode) << 3) | yAddressRegister, out uint yAddress) != 0)
                return -2;

            uint xValue, yValue;
            if (xRead)
            {
                if (d.Read(0, xAddress, out xValue) < 0)
                    return -2;
            }
            else
            {
                if (d.ReadRegister(xRegister, out xValue) < 0)
                    return -2;
            }
            if (yRead)
            {
                if (d.Read(1, yAddress, out yValue) < 0)
                    return -2;
            }
            else
            {
                if (d.ReadRegister(yRegister, out yValue) < 0)
                    return -2;
            }

            int clocks = (typeof(T) == typeof(MoveOnly) ? e.Width : ExecTable[e.Index](d, ref e));
            if (clocks < 0)
                return clocks;

            if (xRead)
            {
                if (d.WriteRegister(xRegister, xValue) < 0)
                    return -2;
            }
            else if (d.Write(0, xAddress, xValue) < 0)
                return -2;
            if (yRead)
            {
                if (d.WriteRegister(yRegister, yValue) < 0)
                    return -2;
            }
            else if (d.Write(1, yAddress, yValue) < 0)
                return -2;
            return clocks;
        }

        private static int _ASM_ABS(DSP d, ref ICacheEntry e)
        {
            int dest = (int)(e.Reg0 & 1);
            long old = d.Accumulator(dest);
            long v = Math.Abs(old);
            v = d.Flags(v, false, v > 0x007FFFFFFFFFFFFFL || v < -0x0080000000000000L, false, true, saturation: 1);
            d.Accumulator(dest, v);
            return e.Width;
        }

        private static int _ASM_ADC(DSP d, ref ICacheEntry e)
        {
            int dest = (int)(e.Reg0 & 1);
            long old = d.Accumulator(dest);
            uint source = (e.Reg0 >> 8) & 255;
            long src = (e.Reg0 & 4) != 0 ? Signed24(d.R[source]) << 24 :
                (e.Reg0 & 2) != 0 ? d.Data48(source != 0) : d.Accumulator((int)source);
            long v = old + src + (d.Reg[SR] & 1);
            v = d.Flags(v, (ulong)(old & AccMask) + (ulong)(src & AccMask) + (d.Reg[SR] & 1) > (ulong)AccMask, v > 0x007FFFFFFFFFFFFFL || v < -0x0080000000000000L, true, true, saturation: 1);
            d.Accumulator(dest, v);
            return e.Width;
        }

        private static int _ASM_ADD(DSP d, ref ICacheEntry e)
        {
            int dest = (int)(e.Reg0 & 1);
            if ((e.Form & 128) == 0)
            {
                int n = (int)e.Reg0;
                long oldValue = d.Accumulator(n);
                long operand = Signed24(e.Reg1) << 24, value = oldValue + operand;
                value = d.Flags(value, (ulong)(oldValue & AccMask) + (ulong)(operand & AccMask) > (ulong)AccMask, value > 0x007FFFFFFFFFFFFFL || value < -0x0080000000000000L, saturation: 1);
                d.Accumulator(n, value);
                return e.Width;
            }
            long old = d.Accumulator(dest);
            uint source = (e.Reg0 >> 8) & 255;
            long src = (e.Reg0 & 4) != 0 ? Signed24(d.R[source]) << 24 :
                (e.Reg0 & 2) != 0 ? d.Data48(source != 0) : d.Accumulator((int)source);
            long v = old + src;
            v = d.Flags(v, (ulong)(old & AccMask) + (ulong)(src & AccMask) > (ulong)AccMask, v > 0x007FFFFFFFFFFFFFL || v < -0x0080000000000000L, true, true, saturation: 1);
            d.Accumulator(dest, v);
            return e.Width;
        }

        private static int _ASM_ADDL(DSP d, ref ICacheEntry e)
        {
            int dest = (int)(e.Reg0 & 1);
            long old = d.Accumulator(dest);
            uint source = (e.Reg0 >> 8) & 255;
            long src = (e.Reg0 & 4) != 0 ? Signed24(d.R[source]) << 24 :
                (e.Reg0 & 2) != 0 ? d.Data48(source != 0) : d.Accumulator((int)source);
            long v = (old << 1) + src;
            v = d.Flags(v, (ulong)((old << 1) & AccMask) + (ulong)(src & AccMask) > (ulong)AccMask, v > 0x007FFFFFFFFFFFFFL || v < -0x0080000000000000L, true, true, saturation: 1);
            d.Accumulator(dest, v);
            return e.Width;
        }

        private static int _ASM_ADDR(DSP d, ref ICacheEntry e)
        {
            int dest = (int)(e.Reg0 & 1);
            long old = d.Accumulator(dest);
            uint source = (e.Reg0 >> 8) & 255;
            long src = (e.Reg0 & 4) != 0 ? Signed24(d.R[source]) << 24 :
                (e.Reg0 & 2) != 0 ? d.Data48(source != 0) : d.Accumulator((int)source);
            long v = (old >> 1) + src;
            v = d.Flags(v, (ulong)((old >> 1) & AccMask) + (ulong)(src & AccMask) > (ulong)AccMask, v > 0x007FFFFFFFFFFFFFL || v < -0x0080000000000000L, true, true, saturation: 1);
            d.Accumulator(dest, v);
            return e.Width;
        }

        private static int _ASM_AND(DSP d, ref ICacheEntry e)
        {
            int dest = (int)(e.Reg0 & 1);
            if ((e.Form & 128) == 0)
            {
                int n = (int)e.Reg0;
                long oldValue = d.Accumulator(n);
                uint immediateMid = ((uint)(oldValue >> 24) & 0xFFFFFF) & e.Reg1;
                d.Accumulator(n, (oldValue & ~0xFFFFFF000000L) | ((long)immediateMid << 24));
                d.Reg[SR] = (d.Reg[SR] & ~0xEu) | (immediateMid == 0 ? 4u : 0u) | ((immediateMid & 0x800000) != 0 ? 8u : 0u);
                return e.Width;
            }
            long old = d.Accumulator(dest);
            uint source = (e.Reg0 >> 8) & 255;
            long src = (e.Reg0 & 4) != 0 ? Signed24(d.R[source]) << 24 :
                (e.Reg0 & 2) != 0 ? d.Data48(source != 0) : d.Accumulator((int)source);
            uint mid = (uint)((old & src) >> 24) & 0xFFFFFF;
            d.Reg[SR] &= ~0xEu;
            if (mid == 0)
                d.Reg[SR] |= 4;
            if ((mid & 0x800000) != 0)
                d.Reg[SR] |= 8;
            d.Accumulator(dest, (old & ~0xFFFFFF000000L) | ((long)mid << 24));
            return e.Width;
        }

        private static int _ASM_ANDI(DSP d, ref ICacheEntry e)
        {
            if (e.Reg0 == 0)
                d.Reg[SR] &= 0xFF00FF | (e.Reg1 << 8);
            else if (e.Reg0 == 1)
                d.Reg[SR] &= 0xFFFF00 | e.Reg1;
            else
                d.Reg[OMR] &= 0xFFFF00 | e.Reg1;
            return 1;
        }

        private static int _ASM_ASL(DSP d, ref ICacheEntry e)
        {
            return Shift(d, ref e, true, true);
        }

        private static int _ASM_ASR(DSP d, ref ICacheEntry e)
        {
            return Shift(d, ref e, false, true);
        }

        private static int _ASM_BCC(DSP d, ref ICacheEntry e)
        {
            if (!d.Condition(e.Reg1))
                return 2;
            uint offset = e.Form % 3 == 2 ? d.R[R0 + (int)e.Reg0] : e.Reg0;
            d.runState.GlobalIndex = (d.GlobalIndex - (uint)e.Width + offset) & 0xFFFFFF;
            return 3;
        }

        private static int _ASM_BCHG(DSP d, ref ICacheEntry e)
        {
            int mode = e.Form >= 48 ? 4 : e.Form & 3, space = (int)((e.Reg3 >> 6) & 1);
            uint address = e.Reg1, value;
            if (mode == 3)
            {
                if (d.ReadRegister(e.Reg1, out value) < 0)
                    return -2;
            }
            else
            {
                if (mode == 1 && d.Address(e.Reg1, out address) != 0)
                    return -2;
                if (mode == 2)
                    address = 0xFFFFC0 + e.Reg1;
                if (mode == 4)
                    address = 0xFFFF80 + e.Reg1;
                if (d.Read(space, address, out value) < 0)
                    return -2;
            }
            uint bit = 1u << (int)e.Reg0;
            bool set = (value & bit) != 0;
            d.Reg[SR] = (d.Reg[SR] & ~1u) | (set ? 1u : 0u);
            value = value ^ bit;
            if (mode == 3)
            {
                if (d.WriteRegister(e.Reg1, value) < 0)
                    return -2;
            }
            else if (d.Write(space, address, value) < 0)
                return -2;
            return 2;
        }

        private static int _ASM_BCLR(DSP d, ref ICacheEntry e)
        {
            int mode = e.Form >= 48 ? 4 : e.Form & 3, space = (int)((e.Reg3 >> 6) & 1);
            uint address = e.Reg1, value;
            if (mode == 3)
            {
                if (d.ReadRegister(e.Reg1, out value) < 0)
                    return -2;
            }
            else
            {
                if (mode == 1 && d.Address(e.Reg1, out address) != 0)
                    return -2;
                if (mode == 2)
                    address = 0xFFFFC0 + e.Reg1;
                if (mode == 4)
                    address = 0xFFFF80 + e.Reg1;
                if (d.Read(space, address, out value) < 0)
                    return -2;
            }
            uint bit = 1u << (int)e.Reg0;
            bool set = (value & bit) != 0;
            d.Reg[SR] = (d.Reg[SR] & ~1u) | (set ? 1u : 0u);
            value = value & ~bit;
            if (mode == 3)
            {
                if (d.WriteRegister(e.Reg1, value) < 0)
                    return -2;
            }
            else if (d.Write(space, address, value) < 0)
                return -2;
            return 2;
        }

        private static int _ASM_BRA(DSP d, ref ICacheEntry e)
        {
            uint offset = e.Form % 3 == 2 ? d.R[R0 + (int)e.Reg0] : e.Reg0;
            d.runState.GlobalIndex = (d.GlobalIndex - (uint)e.Width + offset) & 0xFFFFFF;
            return 3;
        }

        private static int _ASM_BRCLR(DSP d, ref ICacheEntry e)
        {
            int mode = e.Form >= 48 ? 4 : e.Form & 3, space = (int)((e.Reg3 >> 6) & 1);
            uint address = e.Reg1, value;
            if (mode == 3)
            {
                if (d.ReadRegister(e.Reg1, out value) < 0)
                    return -2;
            }
            else
            {
                if (mode == 1 && d.Address(e.Reg1, out address) != 0)
                    return -2;
                if (mode == 2)
                    address = 0xFFFFC0 + e.Reg1;
                if (mode == 4)
                    address = 0xFFFF80 + e.Reg1;
                if (d.Read(space, address, out value) < 0)
                    return -2;
            }
            uint bit = 1u << (int)e.Reg0;
            bool set = (value & bit) != 0;
            if (!set)
            {
                d.runState.GlobalIndex = (d.GlobalIndex - (uint)e.Width + e.Reg2) & 0xFFFFFF;
                return 4;
            }
            return 3;
        }

        private static int _ASM_BRKCC(DSP d, ref ICacheEntry e)
        {
            if (!d.Condition(e.Reg0))
                return 1;
            if ((d.Reg[SR] & 0x8000) == 0)
                return -2;
            uint next = (d.Reg[LA] + 1) & 0xFFFFFF;
            if (d.EndLoop() < 0)
                return -2;
            d.runState.GlobalIndex = next;
            return 3;
        }

        private static int _ASM_BRSET(DSP d, ref ICacheEntry e)
        {
            int mode = e.Form >= 48 ? 4 : e.Form & 3, space = (int)((e.Reg3 >> 6) & 1);
            uint address = e.Reg1, value;
            if (mode == 3)
            {
                if (d.ReadRegister(e.Reg1, out value) < 0)
                    return -2;
            }
            else
            {
                if (mode == 1 && d.Address(e.Reg1, out address) != 0)
                    return -2;
                if (mode == 2)
                    address = 0xFFFFC0 + e.Reg1;
                if (mode == 4)
                    address = 0xFFFF80 + e.Reg1;
                if (d.Read(space, address, out value) < 0)
                    return -2;
            }
            uint bit = 1u << (int)e.Reg0;
            bool set = (value & bit) != 0;
            if (set)
            {
                d.runState.GlobalIndex = (d.GlobalIndex - (uint)e.Width + e.Reg2) & 0xFFFFFF;
                return 4;
            }
            return 3;
        }

        private static int _ASM_BSCC(DSP d, ref ICacheEntry e)
        {
            if (!d.Condition(e.Reg1))
                return 2;
            uint offset = e.Form % 3 == 2 ? d.R[R0 + (int)e.Reg0] : e.Reg0;
            if (d.Push(d.GlobalIndex, d.Reg[SR]) < 0)
                return -2;
            d.runState.GlobalIndex = (d.GlobalIndex - (uint)e.Width + offset) & 0xFFFFFF;
            return 3;
        }

        private static int _ASM_BSCLR(DSP d, ref ICacheEntry e)
        {
            int mode = e.Form >= 48 ? 4 : e.Form & 3, space = (int)((e.Reg3 >> 6) & 1);
            uint address = e.Reg1, value;
            if (mode == 3)
            {
                if (d.ReadRegister(e.Reg1, out value) < 0)
                    return -2;
            }
            else
            {
                if (mode == 1 && d.Address(e.Reg1, out address) != 0)
                    return -2;
                if (mode == 2)
                    address = 0xFFFFC0 + e.Reg1;
                if (mode == 4)
                    address = 0xFFFF80 + e.Reg1;
                if (d.Read(space, address, out value) < 0)
                    return -2;
            }
            uint bit = 1u << (int)e.Reg0;
            bool set = (value & bit) != 0;
            if (!set)
            {
                if (d.Push(d.GlobalIndex, d.Reg[SR]) < 0)
                    return -2;
                d.runState.GlobalIndex = (d.GlobalIndex - (uint)e.Width + e.Reg2) & 0xFFFFFF;
                return 4;
            }
            return 3;
        }

        private static int _ASM_BSET(DSP d, ref ICacheEntry e)
        {
            int mode = e.Form >= 48 ? 4 : e.Form & 3, space = (int)((e.Reg3 >> 6) & 1);
            uint address = e.Reg1, value;
            if (mode == 3)
            {
                if (d.ReadRegister(e.Reg1, out value) < 0)
                    return -2;
            }
            else
            {
                if (mode == 1 && d.Address(e.Reg1, out address) != 0)
                    return -2;
                if (mode == 2)
                    address = 0xFFFFC0 + e.Reg1;
                if (mode == 4)
                    address = 0xFFFF80 + e.Reg1;
                if (d.Read(space, address, out value) < 0)
                    return -2;
            }
            uint bit = 1u << (int)e.Reg0;
            bool set = (value & bit) != 0;
            d.Reg[SR] = (d.Reg[SR] & ~1u) | (set ? 1u : 0u);
            value = value | bit;
            if (mode == 3)
            {
                if (d.WriteRegister(e.Reg1, value) < 0)
                    return -2;
            }
            else if (d.Write(space, address, value) < 0)
                return -2;
            return 2;
        }

        private static int _ASM_BSR(DSP d, ref ICacheEntry e)
        {
            uint offset = e.Form % 3 == 2 ? d.R[R0 + (int)e.Reg0] : e.Reg0;
            if (d.Push(d.GlobalIndex, d.Reg[SR]) < 0)
                return -2;
            d.runState.GlobalIndex = (d.GlobalIndex - (uint)e.Width + offset) & 0xFFFFFF;
            return 3;
        }

        private static int _ASM_BSSET(DSP d, ref ICacheEntry e)
        {
            int mode = e.Form >= 48 ? 4 : e.Form & 3, space = (int)((e.Reg3 >> 6) & 1);
            uint address = e.Reg1, value;
            if (mode == 3)
            {
                if (d.ReadRegister(e.Reg1, out value) < 0)
                    return -2;
            }
            else
            {
                if (mode == 1 && d.Address(e.Reg1, out address) != 0)
                    return -2;
                if (mode == 2)
                    address = 0xFFFFC0 + e.Reg1;
                if (mode == 4)
                    address = 0xFFFF80 + e.Reg1;
                if (d.Read(space, address, out value) < 0)
                    return -2;
            }
            uint bit = 1u << (int)e.Reg0;
            bool set = (value & bit) != 0;
            if (set)
            {
                if (d.Push(d.GlobalIndex, d.Reg[SR]) < 0)
                    return -2;
                d.runState.GlobalIndex = (d.GlobalIndex - (uint)e.Width + e.Reg2) & 0xFFFFFF;
                return 4;
            }
            return 3;
        }

        private static int _ASM_BTST(DSP d, ref ICacheEntry e)
        {
            int mode = e.Form >= 48 ? 4 : e.Form & 3, space = (int)((e.Reg3 >> 6) & 1);
            uint address = e.Reg1, value;
            if (mode == 3)
            {
                if (d.ReadRegister(e.Reg1, out value) < 0)
                    return -2;
            }
            else
            {
                if (mode == 1 && d.Address(e.Reg1, out address) != 0)
                    return -2;
                if (mode == 2)
                    address = 0xFFFFC0 + e.Reg1;
                if (mode == 4)
                    address = 0xFFFF80 + e.Reg1;
                if (d.Read(space, address, out value) < 0)
                    return -2;
            }
            uint bit = 1u << (int)e.Reg0;
            bool set = (value & bit) != 0;
            d.Reg[SR] = (d.Reg[SR] & ~1u) | (set ? 1u : 0u);
            return 2;
        }

        private static int _ASM_CLB(DSP d, ref ICacheEntry e)
        {
            long v = d.Accumulator((int)e.Reg1);
            ulong bits = (ulong)(v < 0 ? ~v : v) & (ulong)AccMask;
            int result = v == 0 ? 0 : 17 - BitOperations.LeadingZeroCount(bits);
            d.Accumulator((int)e.Reg0, (long)result << 24);
            d.Reg[SR] = (d.Reg[SR] & ~14u) | (result == 0 ? 4u : 0u) | (result < 0 ? 8u : 0u);
            return e.Width;
        }

        private static int _ASM_CLR(DSP d, ref ICacheEntry e)
        {
            int dest = (int)(e.Reg0 & 1);
            long old = d.Accumulator(dest);
            long v = 0;
            d.Flags(v, false, v > 0x007FFFFFFFFFFFFFL || v < -0x0080000000000000L, false, true);
            d.Accumulator(dest, v);
            return e.Width;
        }

        private static int _ASM_CMP(DSP d, ref ICacheEntry e)
        {
            int dest = (int)(e.Reg0 & 1);
            if ((e.Form & 128) == 0)
            {
                int n = (int)e.Reg0;
                long oldValue = d.Accumulator(n);
                long operand = Signed24(e.Reg1) << 24, value = oldValue - operand;
                d.Flags(value, (oldValue & AccMask) < (operand & AccMask), value > 0x007FFFFFFFFFFFFFL || value < -0x0080000000000000L);
                return e.Width;
            }
            long old = d.Accumulator(dest);
            uint source = (e.Reg0 >> 8) & 255;
            long src = (e.Reg0 & 4) != 0 ? Signed24(d.R[source]) << 24 :
                (e.Reg0 & 2) != 0 ? d.Data48(source != 0) : d.Accumulator((int)source);
            long v = old - src;
            d.Flags(v, (ulong)(old & AccMask) < (ulong)(src & AccMask), v > 0x007FFFFFFFFFFFFFL || v < -0x0080000000000000L, true, true);
            return e.Width;
        }

        private static int _ASM_CMPM(DSP d, ref ICacheEntry e)
        {
            int dest = (int)(e.Reg0 & 1);
            long old = d.Accumulator(dest);
            uint source = (e.Reg0 >> 8) & 255;
            long src = (e.Reg0 & 4) != 0 ? Signed24(d.R[source]) << 24 :
                (e.Reg0 & 2) != 0 ? d.Data48(source != 0) : d.Accumulator((int)source);
            long v = Math.Abs(old) - Math.Abs(src);
            d.Flags(v, (ulong)(Math.Abs(old) & AccMask) < (ulong)(Math.Abs(src) & AccMask), v > 0x007FFFFFFFFFFFFFL || v < -0x0080000000000000L, true, true);
            return e.Width;
        }

        private static int _ASM_CMPU(DSP d, ref ICacheEntry e)
        {
            ulong old = (ulong)d.Accumulator((int)e.Reg0) & 0xFFFFFFFFFFFFUL;
            ulong src = e.Reg1 == 0 ? (ulong)d.Accumulator((int)e.Reg0 ^ 1) & 0xFFFFFFFFFFFFUL : (ulong)d.R[MultiplyRegisters[e.Reg1 - 4]] << 24;
            long value = (long)(old - src);
            d.Flags(value, old < src, false);
            return e.Width;
        }

        private static int _ASM_DEC(DSP d, ref ICacheEntry e)
        {
            int n = (int)e.Reg0;
            long value = d.Accumulator(n) - 1;
            value = d.Flags(value, false, value > 0x007FFFFFFFFFFFFFL || value < -0x0080000000000000L, false, saturation: 1);
            d.Accumulator(n, value);
            return 1;
        }

        private static int _ASM_DIV(DSP d, ref ICacheEntry e)
        {
            int n = (int)e.Reg0;
            long old = d.Accumulator(n), divisor = Signed24(d.R[MultiplyRegisters[e.Reg1]]) << 24;
            long shifted = Signed56((old << 1) | (d.Reg[SR] & 1));
            bool overflow = (shifted < 0) != (old < 0);
            long v = Signed56((old < 0) != (divisor < 0) ? shifted + divisor : shifted - divisor);
            d.Accumulator(n, v);
            d.Reg[SR] = (d.Reg[SR] & ~3u) | (v >= 0 ? 1u : 0u) | (overflow ? 0x42u : 0u);
            return e.Width;
        }

        private static int _ASM_DMAC(DSP d, ref ICacheEntry e)
        {
            if ((e.Reg2 & 3) == 1)
                return -1;
            return MultiplyResult(d, ref e, (d.Accumulator((int)e.Reg0) >> 24) + MixedProduct(d, ref e, true), (e.Reg2 & 3) == 0 ? 1 : 0);
        }

        private static int _ASM_DO(DSP d, ref ICacheEntry e)
        {
            return StartLoop(d, ref e, false);
        }

        private static int _ASM_DOR(DSP d, ref ICacheEntry e)
        {
            return StartLoop(d, ref e, true);
        }

        private static int _ASM_ENDDO(DSP d, ref ICacheEntry e) => d.EndLoop() < 0 ? -2 : 2;

        private static int _ASM_EOR(DSP d, ref ICacheEntry e)
        {
            int dest = (int)(e.Reg0 & 1);
            if ((e.Form & 128) == 0)
            {
                int n = (int)e.Reg0;
                long oldValue = d.Accumulator(n);
                uint immediateMid = ((uint)(oldValue >> 24) & 0xFFFFFF) ^ e.Reg1;
                d.Accumulator(n, (oldValue & ~0xFFFFFF000000L) | ((long)immediateMid << 24));
                d.Reg[SR] = (d.Reg[SR] & ~0xEu) | (immediateMid == 0 ? 4u : 0u) | ((immediateMid & 0x800000) != 0 ? 8u : 0u);
                return e.Width;
            }
            long old = d.Accumulator(dest);
            uint source = (e.Reg0 >> 8) & 255;
            long src = (e.Reg0 & 4) != 0 ? Signed24(d.R[source]) << 24 :
                (e.Reg0 & 2) != 0 ? d.Data48(source != 0) : d.Accumulator((int)source);
            uint mid = (uint)((old ^ src) >> 24) & 0xFFFFFF;
            d.Reg[SR] &= ~0xEu;
            if (mid == 0)
                d.Reg[SR] |= 4;
            if ((mid & 0x800000) != 0)
                d.Reg[SR] |= 8;
            d.Accumulator(dest, (old & ~0xFFFFFF000000L) | ((long)mid << 24));
            return e.Width;
        }

        private static int _ASM_EXTRACT(DSP d, ref ICacheEntry e)
        {
            uint control = e.Form == 0 ? d.R[ShiftRegisters[e.Reg1]] : e.Reg1;
            int offset = (int)(control & 63), width = Math.Min(56, (int)((control >> 12) & 63));
            ulong mask = (1UL << width) - 1, bits = offset >= 56 ? 0 : ((ulong)d.Accumulator((int)e.Reg2) & (ulong)AccMask) >> offset;
            long v = (long)(bits & mask);
            if (width > 0 && (v & (1L << (width - 1))) != 0)
                v |= ~(long)mask;
            d.Accumulator((int)e.Reg0, v);
            d.Reg[SR] = (d.Reg[SR] & ~14u) | (v == 0 ? 4u : 0u) | (v < 0 ? 8u : 0u);
            return e.Width;
        }

        private static int _ASM_EXTRACTU(DSP d, ref ICacheEntry e)
        {
            uint control = e.Form == 0 ? d.R[ShiftRegisters[e.Reg1]] : e.Reg1;
            int offset = (int)(control & 63), width = Math.Min(56, (int)((control >> 12) & 63));
            ulong mask = (1UL << width) - 1, bits = offset >= 56 ? 0 : ((ulong)d.Accumulator((int)e.Reg2) & (ulong)AccMask) >> offset;
            long v = (long)(bits & mask);
            d.Accumulator((int)e.Reg0, v);
            d.Reg[SR] = (d.Reg[SR] & ~14u) | (v == 0 ? 4u : 0u) | (v < 0 ? 8u : 0u);
            return e.Width;
        }

        private static int _ASM_INC(DSP d, ref ICacheEntry e)
        {
            int n = (int)e.Reg0;
            long value = d.Accumulator(n) + 1;
            value = d.Flags(value, false, value > 0x007FFFFFFFFFFFFFL || value < -0x0080000000000000L, false, saturation: 1);
            d.Accumulator(n, value);
            return 1;
        }

        private static int _ASM_INSERT(DSP d, ref ICacheEntry e)
        {
            uint control = e.Form == 0 ? d.R[ShiftRegisters[e.Reg1]] : e.Reg1;
            int offset = (int)(control & 63), width = Math.Min(56, (int)((control >> 12) & 63));
            ulong mask = offset >= 56 ? 0 : (((1UL << width) - 1) << offset) & (ulong)AccMask;
            long source = Signed24(d.R[FieldRegisters[e.Reg2]]), old = d.Accumulator((int)e.Reg0);
            long v = (long)(((ulong)old & ~mask) | (((ulong)source << offset) & mask));
            d.Accumulator((int)e.Reg0, v);
            d.Reg[SR] = (d.Reg[SR] & ~14u) | (Signed56(v) == 0 ? 4u : 0u) | (Signed56(v) < 0 ? 8u : 0u);
            return e.Width;
        }

        private static int _ASM_INVALID(DSP d, ref ICacheEntry e) => -1;

        private static int _ASM_JCC(DSP d, ref ICacheEntry e)
        {
            uint target = e.Reg0;
            if (e.Form == 1 && d.Address(e.Reg0, out target) != 0)
                return -2;
            if (!d.Condition(e.Reg1))
                return 2;
            d.runState.GlobalIndex = target;
            return 3;
        }

        private static int _ASM_JCLR(DSP d, ref ICacheEntry e)
        {
            int mode = e.Form >= 48 ? 4 : e.Form & 3, space = (int)((e.Reg3 >> 6) & 1);
            uint address = e.Reg1, value;
            if (mode == 3)
            {
                if (d.ReadRegister(e.Reg1, out value) < 0)
                    return -2;
            }
            else
            {
                if (mode == 1 && d.Address(e.Reg1, out address) != 0)
                    return -2;
                if (mode == 2)
                    address = 0xFFFFC0 + e.Reg1;
                if (mode == 4)
                    address = 0xFFFF80 + e.Reg1;
                if (d.Read(space, address, out value) < 0)
                    return -2;
            }
            uint bit = 1u << (int)e.Reg0;
            bool set = (value & bit) != 0;
            if (!set)
            {
                d.runState.GlobalIndex = e.Reg2;
                return 4;
            }
            return 3;
        }

        private static int _ASM_JMP(DSP d, ref ICacheEntry e)
        {
            uint target = e.Reg0;
            if (e.Form == 1 && d.Address(e.Reg0, out target) != 0)
                return -2;
            d.runState.GlobalIndex = target;
            return 3;
        }

        private static int _ASM_JSCC(DSP d, ref ICacheEntry e)
        {
            uint target = e.Reg0;
            if (e.Form == 1 && d.Address(e.Reg0, out target) != 0)
                return -2;
            if (!d.Condition(e.Reg1))
                return 2;
            if (d.Push(d.GlobalIndex, d.Reg[SR]) < 0)
                return -2;
            d.runState.GlobalIndex = target;
            return 3;
        }

        private static int _ASM_JSCLR(DSP d, ref ICacheEntry e)
        {
            int mode = e.Form >= 48 ? 4 : e.Form & 3, space = (int)((e.Reg3 >> 6) & 1);
            uint address = e.Reg1, value;
            if (mode == 3)
            {
                if (d.ReadRegister(e.Reg1, out value) < 0)
                    return -2;
            }
            else
            {
                if (mode == 1 && d.Address(e.Reg1, out address) != 0)
                    return -2;
                if (mode == 2)
                    address = 0xFFFFC0 + e.Reg1;
                if (mode == 4)
                    address = 0xFFFF80 + e.Reg1;
                if (d.Read(space, address, out value) < 0)
                    return -2;
            }
            uint bit = 1u << (int)e.Reg0;
            bool set = (value & bit) != 0;
            if (!set)
            {
                if (d.Push(d.GlobalIndex, d.Reg[SR]) < 0)
                    return -2;
                d.runState.GlobalIndex = e.Reg2;
                return 4;
            }
            return 3;
        }

        private static int _ASM_JSET(DSP d, ref ICacheEntry e)
        {
            int mode = e.Form >= 48 ? 4 : e.Form & 3, space = (int)((e.Reg3 >> 6) & 1);
            uint address = e.Reg1, value;
            if (mode == 3)
            {
                if (d.ReadRegister(e.Reg1, out value) < 0)
                    return -2;
            }
            else
            {
                if (mode == 1 && d.Address(e.Reg1, out address) != 0)
                    return -2;
                if (mode == 2)
                    address = 0xFFFFC0 + e.Reg1;
                if (mode == 4)
                    address = 0xFFFF80 + e.Reg1;
                if (d.Read(space, address, out value) < 0)
                    return -2;
            }
            uint bit = 1u << (int)e.Reg0;
            bool set = (value & bit) != 0;
            if (set)
            {
                d.runState.GlobalIndex = e.Reg2;
                return 4;
            }
            return 3;
        }

        private static int _ASM_JSR(DSP d, ref ICacheEntry e)
        {
            uint target = e.Reg0;
            if (e.Form == 1 && d.Address(e.Reg0, out target) != 0)
                return -2;
            if (d.Push(d.GlobalIndex, d.Reg[SR]) < 0)
                return -2;
            d.runState.GlobalIndex = target;
            return 3;
        }

        private static int _ASM_JSSET(DSP d, ref ICacheEntry e)
        {
            int mode = e.Form >= 48 ? 4 : e.Form & 3, space = (int)((e.Reg3 >> 6) & 1);
            uint address = e.Reg1, value;
            if (mode == 3)
            {
                if (d.ReadRegister(e.Reg1, out value) < 0)
                    return -2;
            }
            else
            {
                if (mode == 1 && d.Address(e.Reg1, out address) != 0)
                    return -2;
                if (mode == 2)
                    address = 0xFFFFC0 + e.Reg1;
                if (mode == 4)
                    address = 0xFFFF80 + e.Reg1;
                if (d.Read(space, address, out value) < 0)
                    return -2;
            }
            uint bit = 1u << (int)e.Reg0;
            bool set = (value & bit) != 0;
            if (set)
            {
                if (d.Push(d.GlobalIndex, d.Reg[SR]) < 0)
                    return -2;
                d.runState.GlobalIndex = e.Reg2;
                return 4;
            }
            return 3;
        }

        private static int _ASM_LRA(DSP d, ref ICacheEntry e)
        {
            uint offset = e.Form == 0 ? d.R[R0 + e.Reg1] : e.Reg1;
            if (d.WriteRegister(e.Reg0, (d.GlobalIndex - (uint)e.Width + offset) & 0xFFFFFF) < 0)
                return -2;
            return e.Width;
        }

        private static int _ASM_LSL(DSP d, ref ICacheEntry e)
        {
            return Shift(d, ref e, true, false);
        }

        private static int _ASM_LSR(DSP d, ref ICacheEntry e)
        {
            return Shift(d, ref e, false, false);
        }

        private static int _ASM_LUA(DSP d, ref ICacheEntry e)
        {
            uint field = e.Reg1;
            int r = (int)(field & 7);
            uint old = d.Reg[R0 + r];
            long step = e.Form == 0 ? Signed24(e.Reg2) : (field >> 3) switch
            {
                0 => -Signed24(d.R[N0 + r]),
                1 => Signed24(d.R[N0 + r]),
                2 => -1,
                3 => 1,
                _ => 0
            };
            if (d.WriteRegister(e.Reg0, e.Form == 0 ? (uint)(old + step) & 0xFFFFFF : d.Offset(r, old, step)) < 0)
                return -2;
            return e.Width;
        }

        private static int _ASM_MAC(DSP d, ref ICacheEntry e)
        {
            return MultiplyResult(d, ref e, d.Accumulator((int)(e.Reg0 & 1)) + Product(d, ref e), e.Form == 2 ? 0 : 1);
        }

        private static int _ASM_MACI(DSP d, ref ICacheEntry e)
        {
            return MultiplyResult(d, ref e, d.Accumulator((int)(e.Reg0 & 1)) + ImmediateProduct(d, ref e), 1);
        }

        private static int _ASM_MACR(DSP d, ref ICacheEntry e)
        {
            return MultiplyResult(d, ref e, d.Round(d.Accumulator((int)(e.Reg0 & 1)) + Product(d, ref e)), e.Form == 2 ? 0 : 2);
        }

        private static int _ASM_MACRI(DSP d, ref ICacheEntry e)
        {
            return MultiplyResult(d, ref e, d.Round(d.Accumulator((int)(e.Reg0 & 1)) + ImmediateProduct(d, ref e)), 2);
        }

        private static int _ASM_MAX(DSP d, ref ICacheEntry e)
        {
            long a = d.Accumulator(0), b = d.Accumulator(1);
            bool take = a >= b;
            if (take)
                d.Accumulator(1, a);
            d.Reg[SR] = (d.Reg[SR] & ~1u) | (take ? 0u : 1u);
            return e.Width;
        }

        private static int _ASM_MAXM(DSP d, ref ICacheEntry e)
        {
            long a = d.Accumulator(0), b = d.Accumulator(1);
            bool take = Math.Abs(a) >= Math.Abs(b);
            if (take)
                d.Accumulator(1, a);
            d.Reg[SR] = (d.Reg[SR] & ~1u) | (take ? 0u : 1u);
            return e.Width;
        }

        private static int _ASM_MERGE(DSP d, ref ICacheEntry e)
        {
            int dest = (int)e.Reg0;
            uint src = d.R[ShiftRegisters[e.Reg1]], mid = (uint)(d.Accumulator(dest) >> 24) & 0xFFFFFF;
            uint result = (mid << 12 & 0xFFF000) | (src & 0xFFF);
            long v = (d.Accumulator(dest) & ~0xFFFFFF000000L) | ((long)result << 24);
            d.Accumulator(dest, v);
            d.Reg[SR] = (d.Reg[SR] & ~14u) | (result == 0 ? 4u : 0u) | ((result & 0x800000) != 0 ? 8u : 0u);
            return e.Width;
        }

        private static int _ASM_MOVE(DSP d, ref ICacheEntry e)
        {
            // Parallel MOVE operands are committed by the selected parallel handler.
            if ((e.Form & 128) != 0)
                return e.Width;
            uint address = (d.R[R0 + e.Reg1] + e.Reg2) & 0xFFFFFF;
            int space = (e.Form - 1) >> 1;
            if ((e.Form & 1) == 0)
            {
                if (d.Read(space, address, out uint value) < 0)
                    return -2;
                if (d.WriteRegister(e.Reg0, value) < 0)
                    return -2;
            }
            else if (d.ReadRegister(e.Reg0, out uint source) < 0 || d.Write(space, address, source) < 0)
                return -2;
            return e.Width + 1;
        }

        private static int _ASM_MOVEC(DSP d, ref ICacheEntry e)
        {
            if (e.Form < 2)
            {
                if (d.WriteRegister(e.Reg0, e.Reg1) < 0)
                    return -2;
                return e.Width;
            }
            bool toControl = (e.Reg3 & 0x8000) != 0;
            uint address = e.Reg1, value;
            if (e.Form == 4)
            {
                uint registerSource = toControl ? e.Reg1 : e.Reg0;
                uint destination = toControl ? e.Reg0 : e.Reg1;
                if (d.ReadRegister(registerSource, out uint registerValue) < 0 || d.WriteRegister(destination, registerValue) < 0)
                    return -2;
                return 1;
            }
            int immediate = 0, space = (int)((e.Reg3 >> 6) & 1);
            if (e.Form == 2)
            {
                immediate = d.Address(e.Reg1, out address);
                if (immediate < 0)
                    return -2;
            }
            if (toControl)
            {
                if (immediate == 1)
                    value = address;
                else if (d.Read(space, address, out value) < 0)
                    return -2;
                if (d.WriteRegister(e.Reg0, value) < 0)
                    return -2;
            }
            else if (immediate == 1 || d.ReadRegister(e.Reg0, out uint source) < 0 || d.Write(space, address, source) < 0)
                return -2;
            return e.Width + 1;
        }

        private static int _ASM_MOVEM(DSP d, ref ICacheEntry e)
        {
            uint address = e.Reg1;
            if (e.Form == 1 && d.Address(e.Reg1, out address) != 0)
                return -2;
            if ((e.Reg3 & 0x8000) != 0)
            {
                if (d.Read(2, address, out uint value) < 0)
                    return -2;
                if (d.WriteRegister(e.Reg0, value) < 0)
                    return -2;
            }
            else if (d.ReadRegister(e.Reg0, out uint source) < 0 || d.Write(2, address, source) < 0)
                return -2;
            return 2 + e.Width;
        }

        private static int _ASM_MOVEP(DSP d, ref ICacheEntry e)
        {
            uint op = e.Reg3, peripheral = 0xFFFFC0 + (op & 63), address = 0, value;
            int peripheralSpace = (int)((op >> 16) & 1), space = (int)((op >> 6) & 1);
            bool toPeripheral = (op & 0x8000) != 0;
            if (e.Form is 3 or 4)
            {
                peripheral = 0xFFFF80 + (op & 63);
                peripheralSpace = e.Form - 3;
            }
            if (e.Form is 5 or 6)
            {
                peripheral = 0xFFFF80 + ((op >> 1) & 32) + (op & 31);
                peripheralSpace = e.Form - 5;
            }
            if (e.Form is 0 or 5 or 6)
            {
                if (toPeripheral)
                {
                    if (d.ReadRegister(e.Reg0, out uint source) < 0 || d.Write(peripheralSpace, peripheral, source) < 0)
                        return -2;
                }
                else
                {
                    if (d.Read(peripheralSpace, peripheral, out value) < 0)
                        return -2;
                    if (d.WriteRegister(e.Reg0, value) < 0)
                        return -2;
                }
                return 2;
            }
            if (e.Form == 1)
                space = 2;
            if (e.Form == 7)
            {
                space = 2;
                peripheral = 0xFFFF80 + (op & 63);
                peripheralSpace = (int)((op >> 6) & 1);
                toPeripheral = (op & 0x4000) != 0;
            }
            int immediate = d.Address(e.Reg0, out address);
            if (immediate < 0)
                return -2;
            if (toPeripheral)
            {
                if (immediate == 1)
                    value = address;
                else if (d.Read(space, address, out value) < 0)
                    return -2;
                if (d.Write(peripheralSpace, peripheral, value) < 0)
                    return -2;
            }
            else
            {
                if (immediate == 1 || d.Read(peripheralSpace, peripheral, out value) < 0 || d.Write(space, address, value) < 0)
                    return -2;
            }
            return 2 + e.Width;
        }

        private static int _ASM_MPY(DSP d, ref ICacheEntry e)
        {
            return MultiplyResult(d, ref e, Product(d, ref e), e.Form == 2 ? 0 : 1);
        }

        private static int _ASM_MPYI(DSP d, ref ICacheEntry e)
        {
            return MultiplyResult(d, ref e, ImmediateProduct(d, ref e), 1);
        }

        private static int _ASM_MPYR(DSP d, ref ICacheEntry e)
        {
            return MultiplyResult(d, ref e, d.Round(Product(d, ref e)), e.Form == 2 ? 0 : 2);
        }

        private static int _ASM_MPYRI(DSP d, ref ICacheEntry e)
        {
            return MultiplyResult(d, ref e, d.Round(ImmediateProduct(d, ref e)), 2);
        }

        private static int _ASM_NEG(DSP d, ref ICacheEntry e)
        {
            int dest = (int)(e.Reg0 & 1);
            long old = d.Accumulator(dest);
            long v = -old;
            v = d.Flags(v, false, v > 0x007FFFFFFFFFFFFFL || v < -0x0080000000000000L, false, true, saturation: 1);
            d.Accumulator(dest, v);
            return e.Width;
        }

        private static int _ASM_NOP(DSP d, ref ICacheEntry e) => 1;

        private static int _ASM_NORM(DSP d, ref ICacheEntry e)
        {
            int dest = (int)e.Reg0, r = (int)e.Reg1;
            long v = d.Accumulator(dest);
            uint flags = d.Reg[SR];
            if ((flags & 32) != 0)
            {
                v >>= 1;
                d.Reg[R0 + r] = (d.Reg[R0 + r] + 1) & 0xFFFFFF;
            }
            else if ((flags & 20) == 16)
            {
                v <<= 1;
                d.Reg[R0 + r] = (d.Reg[R0 + r] - 1) & 0xFFFFFF;
            }
            d.Accumulator(dest, v);
            d.Flags(v, false, false, false);
            return e.Width;
        }

        private static int _ASM_NORMF(DSP d, ref ICacheEntry e)
        {
            int dest = (int)e.Reg0;
            long v = d.Accumulator(dest);
            int count = (int)Signed24(d.R[ShiftRegisters[e.Reg1]]);
            Int128 wide = count < 0 ? (Int128)v << Math.Min(-count, 56) : v >> Math.Min(count, 55);
            d.Accumulator(dest, (long)wide);
            d.Flags((long)wide, false, wide > 0x007FFFFFFFFFFFFFL || wide < -0x0080000000000000L, false);
            return e.Width;
        }

        private static int _ASM_NOT(DSP d, ref ICacheEntry e)
        {
            int dest = (int)(e.Reg0 & 1);
            long old = d.Accumulator(dest);
            uint mid = ~(uint)(old >> 24) & 0xFFFFFF;
            d.Reg[SR] &= ~0xEu;
            if (mid == 0)
                d.Reg[SR] |= 4;
            if ((mid & 0x800000) != 0)
                d.Reg[SR] |= 8;
            d.Accumulator(dest, (old & ~0xFFFFFF000000L) | ((long)mid << 24));
            return e.Width;
        }

        private static int _ASM_OR(DSP d, ref ICacheEntry e)
        {
            int dest = (int)(e.Reg0 & 1);
            if ((e.Form & 128) == 0)
            {
                int n = (int)e.Reg0;
                long oldValue = d.Accumulator(n);
                uint immediateMid = ((uint)(oldValue >> 24) & 0xFFFFFF) | e.Reg1;
                d.Accumulator(n, (oldValue & ~0xFFFFFF000000L) | ((long)immediateMid << 24));
                d.Reg[SR] = (d.Reg[SR] & ~0xEu) | (immediateMid == 0 ? 4u : 0u) | ((immediateMid & 0x800000) != 0 ? 8u : 0u);
                return e.Width;
            }
            long old = d.Accumulator(dest);
            uint source = (e.Reg0 >> 8) & 255;
            long src = (e.Reg0 & 4) != 0 ? Signed24(d.R[source]) << 24 :
                (e.Reg0 & 2) != 0 ? d.Data48(source != 0) : d.Accumulator((int)source);
            uint mid = (uint)((old | src) >> 24) & 0xFFFFFF;
            d.Reg[SR] &= ~0xEu;
            if (mid == 0)
                d.Reg[SR] |= 4;
            if ((mid & 0x800000) != 0)
                d.Reg[SR] |= 8;
            d.Accumulator(dest, (old & ~0xFFFFFF000000L) | ((long)mid << 24));
            return e.Width;
        }

        private static int _ASM_ORI(DSP d, ref ICacheEntry e)
        {
            if (e.Reg0 == 0)
                d.Reg[SR] |= e.Reg1 << 8;
            else if (e.Reg0 == 1)
                d.Reg[SR] |= e.Reg1;
            else
                d.Reg[OMR] |= e.Reg1;
            return 1;
        }

        private static int _ASM_REP(DSP d, ref ICacheEntry e)
        {
            if (d.LoopCount(ref e, out uint count) < 0)
                return -2;
            d.runState.RepeatAddress = d.GlobalIndex;
            d.runState.RepeatRemaining = count == 0 ? 0x1000000u : count;
            d.runState.RepeatSavedLC = d.Reg[LC];
            d.Reg[LC] = count;
            return 2;
        }

        private static int _ASM_RND(DSP d, ref ICacheEntry e)
        {
            int dest = (int)(e.Reg0 & 1);
            long old = d.Accumulator(dest);
            long v = d.Round(old);
            v = d.Flags(v, false, v > 0x007FFFFFFFFFFFFFL || v < -0x0080000000000000L, false, true, saturation: 2);
            d.Accumulator(dest, v);
            return e.Width;
        }

        private static int _ASM_ROL(DSP d, ref ICacheEntry e)
        {
            int dest = (int)(e.Reg0 & 1);
            long old = d.Accumulator(dest);
            uint mid = (uint)(old >> 24) & 0xFFFFFF;
            bool carry = (mid & 0x800000) != 0;
            mid = ((mid << 1) | (d.Reg[SR] & 1)) & 0xFFFFFF;
            d.Reg[SR] = (d.Reg[SR] & ~1u) | (carry ? 1u : 0u);
            d.Reg[SR] &= ~0xEu;
            if (mid == 0)
                d.Reg[SR] |= 4;
            if ((mid & 0x800000) != 0)
                d.Reg[SR] |= 8;
            d.Accumulator(dest, (old & ~0xFFFFFF000000L) | ((long)mid << 24));
            return e.Width;
        }

        private static int _ASM_ROR(DSP d, ref ICacheEntry e)
        {
            int dest = (int)(e.Reg0 & 1);
            long old = d.Accumulator(dest);
            uint mid = (uint)(old >> 24) & 0xFFFFFF;
            bool carry = (mid & 1) != 0;
            mid = (mid >> 1) | ((d.Reg[SR] & 1) << 23);
            d.Reg[SR] = (d.Reg[SR] & ~1u) | (carry ? 1u : 0u);
            d.Reg[SR] &= ~0xEu;
            if (mid == 0)
                d.Reg[SR] |= 4;
            if ((mid & 0x800000) != 0)
                d.Reg[SR] |= 8;
            d.Accumulator(dest, (old & ~0xFFFFFF000000L) | ((long)mid << 24));
            return e.Width;
        }

        private static int _ASM_RTI(DSP d, ref ICacheEntry e)
        {
            if (d.Pop(out uint pc, out uint sr) < 0)
                return -2;
            d.runState.GlobalIndex = pc;
            d.Reg[SR] = sr;
            return 3;
        }

        private static int _ASM_RTS(DSP d, ref ICacheEntry e)
        {
            if (d.Pop(out uint pc, out _) < 0)
                return -2;
            d.runState.GlobalIndex = pc;
            return 3;
        }

        private static int _ASM_SBC(DSP d, ref ICacheEntry e)
        {
            int dest = (int)(e.Reg0 & 1);
            long old = d.Accumulator(dest);
            uint source = (e.Reg0 >> 8) & 255;
            long src = (e.Reg0 & 4) != 0 ? Signed24(d.R[source]) << 24 :
                (e.Reg0 & 2) != 0 ? d.Data48(source != 0) : d.Accumulator((int)source);
            long v = old - src - (d.Reg[SR] & 1);
            v = d.Flags(v, (ulong)(old & AccMask) < (ulong)(src & AccMask) + (d.Reg[SR] & 1), v > 0x007FFFFFFFFFFFFFL || v < -0x0080000000000000L, true, true, saturation: 1);
            d.Accumulator(dest, v);
            return e.Width;
        }

        private static int _ASM_STOP(DSP d, ref ICacheEntry e)
        {
            d.runState.Stopped = true;
            return 10;
        }

        private static int _ASM_SUB(DSP d, ref ICacheEntry e)
        {
            int dest = (int)(e.Reg0 & 1);
            if ((e.Form & 128) == 0)
            {
                int n = (int)e.Reg0;
                long oldValue = d.Accumulator(n);
                long operand = Signed24(e.Reg1) << 24, value = oldValue - operand;
                value = d.Flags(value, (oldValue & AccMask) < (operand & AccMask), value > 0x007FFFFFFFFFFFFFL || value < -0x0080000000000000L, saturation: 1);
                d.Accumulator(n, value);
                return e.Width;
            }
            long old = d.Accumulator(dest);
            uint source = (e.Reg0 >> 8) & 255;
            long src = (e.Reg0 & 4) != 0 ? Signed24(d.R[source]) << 24 :
                (e.Reg0 & 2) != 0 ? d.Data48(source != 0) : d.Accumulator((int)source);
            long v = old - src;
            v = d.Flags(v, (ulong)(old & AccMask) < (ulong)(src & AccMask), v > 0x007FFFFFFFFFFFFFL || v < -0x0080000000000000L, true, true, saturation: 1);
            d.Accumulator(dest, v);
            return e.Width;
        }

        private static int _ASM_SUBL(DSP d, ref ICacheEntry e)
        {
            int dest = (int)(e.Reg0 & 1);
            long old = d.Accumulator(dest);
            uint source = (e.Reg0 >> 8) & 255;
            long src = (e.Reg0 & 4) != 0 ? Signed24(d.R[source]) << 24 :
                (e.Reg0 & 2) != 0 ? d.Data48(source != 0) : d.Accumulator((int)source);
            long v = (old << 1) - src;
            v = d.Flags(v, (ulong)((old << 1) & AccMask) < (ulong)(src & AccMask), v > 0x007FFFFFFFFFFFFFL || v < -0x0080000000000000L, true, true, saturation: 1);
            d.Accumulator(dest, v);
            return e.Width;
        }

        private static int _ASM_SUBR(DSP d, ref ICacheEntry e)
        {
            int dest = (int)(e.Reg0 & 1);
            long old = d.Accumulator(dest);
            uint source = (e.Reg0 >> 8) & 255;
            long src = (e.Reg0 & 4) != 0 ? Signed24(d.R[source]) << 24 :
                (e.Reg0 & 2) != 0 ? d.Data48(source != 0) : d.Accumulator((int)source);
            long v = (old >> 1) - src;
            v = d.Flags(v, (ulong)((old >> 1) & AccMask) < (ulong)(src & AccMask), v > 0x007FFFFFFFFFFFFFL || v < -0x0080000000000000L, true, true, saturation: 1);
            d.Accumulator(dest, v);
            return e.Width;
        }

        private static int _ASM_TCC(DSP d, ref ICacheEntry e)
        {
            if (!d.Condition(e.Reg0))
                return e.Width;
            if (e.Form != 2)
            {
                int dest = (int)(e.Reg1 & 1), src = (int)(e.Reg1 >> 1);
                long value = src == 0 ? d.Accumulator(dest ^ 1) : Signed24(d.R[MultiplyRegisters[src - 4]]) << 24;
                d.Accumulator(dest, value);
            }
            if (e.Form != 0)
                d.R[R0 + (e.Reg2 >> 3)] = d.R[R0 + (e.Reg2 & 7)];
            return e.Width;
        }

        private static int _ASM_TFR(DSP d, ref ICacheEntry e)
        {
            int dest = (int)(e.Reg0 & 1);
            long old = d.Accumulator(dest);
            uint source = (e.Reg0 >> 8) & 255;
            long src = (e.Reg0 & 4) != 0 ? Signed24(d.R[source]) << 24 :
                (e.Reg0 & 2) != 0 ? d.Data48(source != 0) : d.Accumulator((int)source);
            long v = src;
            d.Flags(v, false, v > 0x007FFFFFFFFFFFFFL || v < -0x0080000000000000L, false, false);
            d.Accumulator(dest, v);
            return e.Width;
        }

        private static int _ASM_TST(DSP d, ref ICacheEntry e)
        {
            int dest = (int)(e.Reg0 & 1);
            long old = d.Accumulator(dest);
            long v = old;
            d.Flags(v, false, v > 0x007FFFFFFFFFFFFFL || v < -0x0080000000000000L, false, true);
            return e.Width;
        }

        private static int _ASM_VSL(DSP d, ref ICacheEntry e)
        {
            if (d.Address(e.Reg1, out uint address) != 0)
                return -2;
            int n = (int)e.Reg0;
            if (d.Write(0, address, d.R[A1 + n]) < 0 || d.Write(1, address, ((d.R[A0 + n] << 1) | e.Reg2) & 0xFFFFFF) < 0)
                return -2;
            return e.Width;
        }

        private static int _ASM_WAIT(DSP d, ref ICacheEntry e)
        {
            d.runState.Waiting = true;
            return 10;
        }
    }
}
