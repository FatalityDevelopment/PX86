using System.Runtime.CompilerServices;
using static PX86.DSP56300;

namespace PX86.XBOXEmulator.DSP
{
    public sealed unsafe partial class DSP
    {
        public readonly uint[] R = GC.AllocateArray<uint>(64, pinned: true);
        private readonly uint* Reg;
        private readonly uint[] stackPC = GC.AllocateArray<uint>(16, pinned: true), stackSR = GC.AllocateArray<uint>(16, pinned: true);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long Accumulator(int n)
        {
            ulong word = ((ulong)(R[A2 + n] & 255) << 48) | ((ulong)R[A1 + n] << 24) | R[A0 + n];
            return (long)(word << 8) >> 8;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Accumulator(int n, long value)
        {
            R[A0 + n] = (uint)value & 0xFFFFFF;
            R[A1 + n] = (uint)(value >> 24) & 0xFFFFFF;
            R[A2 + n] = (uint)(value >> 48) & 255;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static long Signed24(uint value) => (int)(value << 8) >> 8;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static long Signed48(ulong value) => (long)(value << 16) >> 16;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int ReadRegister(uint r, out uint value)
        {
            if (r == A || r == B)
            {
                long v = Accumulator((int)r - A);
                if ((Reg[SR] & 0xC00) == 0x400)
                    v >>= 1;
                else if ((Reg[SR] & 0xC00) == 0x800)
                    v <<= 1;
                if (v > 0x7FFFFFFFFFFFL)
                {
                    Reg[SR] |= 0x40;
                    value = 0x7FFFFF;
                    return 0;
                }
                if (v < -0x800000000000L)
                {
                    Reg[SR] |= 0x40;
                    value = 0x800000;
                    return 0;
                }
                value = (uint)(v >> 24) & 0xFFFFFF;
                return 0;
            }
            if (r == SSH)
                return Pop(out value, out _);
            value = r is A2 or B2 ? unchecked((uint)(int)(sbyte)R[r]) & 0xFFFFFF :
                r == SSL ? stackSR[runState.StackDepth] : R[r];
            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int WriteRegister(uint r, uint value)
        {
            value &= 0xFFFFFF;
            if (r == A || r == B)
            {
                Accumulator((int)r - A, Signed24(value) << 24);
                return 0;
            }
            if (r == A2 || r == B2)
                value &= 255;
            // Stack expansion is a separate processor feature; the internal stack remains 16 entries.
            if (r == SSH)
            {
                // Explicit SSH writes push only the high half; SSL is not modified.
                if (runState.StackDepth == 15)
                {
                    LastError = "DSP hardware stack overflow on SSH write.";
                    return -2;
                }
                return Push(value, stackSR[runState.StackDepth + 1]);
            }
            if (r == SSL)
            {
                stackSR[runState.StackDepth] = value;
                return 0;
            }
            if (r == SP)
            {
                runState.StackDepth = (int)(value & 15);
                Reg[SC] = (uint)runState.StackDepth;
            }
            R[r] = value;
            return 0;
        }

        private int Push(uint pc, uint sr)
        {
            if (runState.StackDepth == 15)
            {
                LastError = $"DSP hardware stack overflow: SP={Reg[SP]:X6}, SC={Reg[SC]:X6}, LA={Reg[LA]:X6}, LC={Reg[LC]:X6}, SR={Reg[SR]:X6}, SSH={stackPC[15]:X6}.";
                return -2;
            }
            int n = ++runState.StackDepth;
            stackPC[n] = pc;
            stackSR[n] = sr;
            Reg[SP] = (uint)n;
            Reg[SC] = (uint)n;
            return 0;
        }

        private int Pop(out uint pc, out uint sr)
        {
            pc = sr = 0;
            if (runState.StackDepth == 0)
            {
                LastError = $"DSP hardware stack underflow: SP={Reg[SP]:X6}, SC={Reg[SC]:X6}, LA={Reg[LA]:X6}, LC={Reg[LC]:X6}, SR={Reg[SR]:X6}.";
                return -2;
            }
            int n = runState.StackDepth--;
            pc = stackPC[n];
            sr = stackSR[n];
            Reg[SP] = (uint)runState.StackDepth;
            Reg[SC] = (uint)runState.StackDepth;
            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ulong ReadLongRegister(uint reg)
        {
            if (reg < 4)
            {
                int high = reg == 0 ? A1 : reg == 1 ? B1 : reg == 2 ? X1 : Y1;
                int low = reg == 0 ? A0 : reg == 1 ? B0 : reg == 2 ? X0 : Y0;
                return ((ulong)R[high] << 24) | R[low];
            }
            if (reg < 6)
            {
                long v = Accumulator((int)reg - 4);
                if ((Reg[SR] & 0xC00) == 0x400)
                    v >>= 1;
                else if ((Reg[SR] & 0xC00) == 0x800)
                    v <<= 1;
                if (v > 0x7FFFFFFFFFFFL)
                {
                    Reg[SR] |= 64;
                    v = 0x7FFFFFFFFFFFL;
                }
                if (v < -0x800000000000L)
                {
                    Reg[SR] |= 64;
                    v = -0x800000000000L;
                }
                return (ulong)v & 0xFFFFFFFFFFFFUL;
            }
            uint first = reg == 6 ? (uint)A : B, second = reg == 6 ? (uint)B : A;
            // Both operands are necessarily A/B, never a stack register.
            ReadRegister(first, out uint highValue);
            ReadRegister(second, out uint lowValue);
            return ((ulong)highValue << 24) | lowValue;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteLongRegister(uint reg, ulong value)
        {
            uint high = (uint)(value >> 24) & 0xFFFFFF, low = (uint)value & 0xFFFFFF;
            if (reg < 4)
            {
                int h = reg == 0 ? A1 : reg == 1 ? B1 : reg == 2 ? X1 : Y1;
                int l = reg == 0 ? A0 : reg == 1 ? B0 : reg == 2 ? X0 : Y0;
                R[h] = high;
                R[l] = low;
                return;
            }
            if (reg < 6)
            {
                Accumulator((int)reg - 4, Signed48(value));
                return;
            }
            WriteRegister(reg == 6 ? (uint)A : B, high);
            WriteRegister(reg == 6 ? (uint)B : A, low);
        }
    }
}
