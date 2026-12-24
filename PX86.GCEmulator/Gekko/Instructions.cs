using System.Numerics;
using PX86.GCEmulator.Memory;
using ICacheEntry = PX86.Gekko.ICacheEntry;

namespace PX86.GCEmulator.Gekko
{
    public unsafe partial class Gekko
    {
        //=================================================================== Integer arithmetic
        public static int _ASM_ADD(Gekko cpu, ref ICacheEntry op)
        {
            uint a = cpu.GPr[op.Ra].u32;
            uint b = cpu.GPr[op.Rb].u32;
            uint carry = 0u;
            ulong wide = (ulong)a + b + carry;
            uint result = (uint)wide;
            long signedResult = (long)(int)a + (int)b + carry;
            if (op.OE != 0)
            {
                bool overflow = signedResult > int.MaxValue || signedResult < int.MinValue;
                cpu.SPr[XER] = (cpu.SPr[XER] & ~XER_OV) | (overflow ? XER_OV | XER_SO : 0);
            }
            cpu.GPr[op.Rd].u32 = result;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_ADDC(Gekko cpu, ref ICacheEntry op)
        {
            uint a = cpu.GPr[op.Ra].u32;
            uint b = cpu.GPr[op.Rb].u32;
            uint carry = 0u;
            ulong wide = (ulong)a + b + carry;
            uint result = (uint)wide;
            long signedResult = (long)(int)a + (int)b + carry;
            cpu.SPr[XER] = (cpu.SPr[XER] & ~XER_CA) | (wide > uint.MaxValue ? XER_CA : 0);
            if (op.OE != 0)
            {
                bool overflow = signedResult > int.MaxValue || signedResult < int.MinValue;
                cpu.SPr[XER] = (cpu.SPr[XER] & ~XER_OV) | (overflow ? XER_OV | XER_SO : 0);
            }
            cpu.GPr[op.Rd].u32 = result;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_ADDE(Gekko cpu, ref ICacheEntry op)
        {
            uint a = cpu.GPr[op.Ra].u32;
            uint b = cpu.GPr[op.Rb].u32;
            uint carry = ((cpu.SPr[XER] & XER_CA) != 0 ? 1u : 0u);
            ulong wide = (ulong)a + b + carry;
            uint result = (uint)wide;
            long signedResult = (long)(int)a + (int)b + carry;
            cpu.SPr[XER] = (cpu.SPr[XER] & ~XER_CA) | (wide > uint.MaxValue ? XER_CA : 0);
            if (op.OE != 0)
            {
                bool overflow = signedResult > int.MaxValue || signedResult < int.MinValue;
                cpu.SPr[XER] = (cpu.SPr[XER] & ~XER_OV) | (overflow ? XER_OV | XER_SO : 0);
            }
            cpu.GPr[op.Rd].u32 = result;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_ADDI(Gekko cpu, ref ICacheEntry op)
        {
            uint a = op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32;
            uint immediate = unchecked((uint)(int)op.Displacement);
            uint result = a + immediate;
            cpu.GPr[op.Rd].u32 = result;
            
            return 0;
        }

        public static int _ASM_ADDIC(Gekko cpu, ref ICacheEntry op)
        {
            uint a = cpu.GPr[op.Ra].u32;
            uint immediate = unchecked((uint)(int)op.Displacement);
            ulong wide = (ulong)a + immediate;
            uint result = (uint)wide;
            cpu.SPr[XER] = (cpu.SPr[XER] & ~XER_CA) | (wide > uint.MaxValue ? XER_CA : 0);
            cpu.GPr[op.Rd].u32 = result;
            
            return 0;
        }

        public static int _ASM_ADDIC_(Gekko cpu, ref ICacheEntry op)
        {
            uint a = cpu.GPr[op.Ra].u32;
            uint immediate = unchecked((uint)(int)op.Displacement);
            ulong wide = (ulong)a + immediate;
            uint result = (uint)wide;
            cpu.SPr[XER] = (cpu.SPr[XER] & ~XER_CA) | (wide > uint.MaxValue ? XER_CA : 0);
            cpu.GPr[op.Rd].u32 = result;
            *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_ADDIS(Gekko cpu, ref ICacheEntry op)
        {
            uint a = op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32;
            uint immediate = unchecked((uint)(int)op.Displacement) << 16;
            uint result = a + immediate;
            cpu.GPr[op.Rd].u32 = result;
            
            return 0;
        }

        public static int _ASM_ADDME(Gekko cpu, ref ICacheEntry op)
        {
            uint a = cpu.GPr[op.Ra].u32;
            uint carry = (cpu.SPr[XER] & XER_CA) != 0 ? 1u : 0;
            ulong wide = (ulong)a + uint.MaxValue + carry;
            uint result = (uint)wide;
            cpu.SPr[XER] = (cpu.SPr[XER] & ~XER_CA) | (wide > uint.MaxValue ? XER_CA : 0);
            if (op.OE != 0)
            {
                long signedResult = (long)(int)a - 1 + carry;
                bool overflow = signedResult > int.MaxValue || signedResult < int.MinValue;
                cpu.SPr[XER] = (cpu.SPr[XER] & ~XER_OV) | (overflow ? XER_OV | XER_SO : 0);
            }
            cpu.GPr[op.Rd].u32 = result;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_ADDZE(Gekko cpu, ref ICacheEntry op)
        {
            uint a = cpu.GPr[op.Ra].u32;
            uint b = 0u;
            uint carry = ((cpu.SPr[XER] & XER_CA) != 0 ? 1u : 0u);
            ulong wide = (ulong)a + b + carry;
            uint result = (uint)wide;
            long signedResult = (long)(int)a + (int)b + carry;
            cpu.SPr[XER] = (cpu.SPr[XER] & ~XER_CA) | (wide > uint.MaxValue ? XER_CA : 0);
            if (op.OE != 0)
            {
                bool overflow = signedResult > int.MaxValue || signedResult < int.MinValue;
                cpu.SPr[XER] = (cpu.SPr[XER] & ~XER_OV) | (overflow ? XER_OV | XER_SO : 0);
            }
            cpu.GPr[op.Rd].u32 = result;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_DIVW(Gekko cpu, ref ICacheEntry op)
        {
            int a = cpu.GPr[op.Ra].s32;
            int b = cpu.GPr[op.Rb].s32;
            bool overflow = b == 0 || (a == int.MinValue && b == -1);
            uint result = overflow ? 0u : unchecked((uint)(a / b));
            if (op.OE != 0)
                cpu.SPr[XER] = (cpu.SPr[XER] & ~XER_OV) | (overflow ? XER_OV | XER_SO : 0);
            cpu.GPr[op.Rd].u32 = result;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_DIVWU(Gekko cpu, ref ICacheEntry op)
        {
            uint a = cpu.GPr[op.Ra].u32;
            uint b = cpu.GPr[op.Rb].u32;
            bool overflow = b == 0;
            uint result = overflow ? 0u : unchecked((uint)(a / b));
            if (op.OE != 0)
                cpu.SPr[XER] = (cpu.SPr[XER] & ~XER_OV) | (overflow ? XER_OV | XER_SO : 0);
            cpu.GPr[op.Rd].u32 = result;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_MULHW(Gekko cpu, ref ICacheEntry op)
        {
            long wide = (long)cpu.GPr[op.Ra].s32 * cpu.GPr[op.Rb].s32;
            uint result = unchecked((uint)(wide >> 32));
            cpu.GPr[op.Rd].u32 = result;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_MULHWU(Gekko cpu, ref ICacheEntry op)
        {
            ulong wide = (ulong)cpu.GPr[op.Ra].u32 * cpu.GPr[op.Rb].u32;
            uint result = unchecked((uint)(wide >> 32));
            cpu.GPr[op.Rd].u32 = result;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_MULLI(Gekko cpu, ref ICacheEntry op)
        {
            long wide = (long)cpu.GPr[op.Ra].s32 * op.Displacement;
            uint result = unchecked((uint)(wide));
            cpu.GPr[op.Rd].u32 = result;
            
            return 0;
        }

        public static int _ASM_MULLW(Gekko cpu, ref ICacheEntry op)
        {
            long wide = (long)cpu.GPr[op.Ra].s32 * cpu.GPr[op.Rb].s32;
            uint result = unchecked((uint)(wide));
            long signedResult = wide;
            if (op.OE != 0)
            {
                bool overflow = signedResult > int.MaxValue || signedResult < int.MinValue;
                cpu.SPr[XER] = (cpu.SPr[XER] & ~XER_OV) | (overflow ? XER_OV | XER_SO : 0);
            }
            cpu.GPr[op.Rd].u32 = result;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_NEG(Gekko cpu, ref ICacheEntry op)
        {
            long signedResult = -(long)cpu.GPr[op.Ra].s32;
            uint result = unchecked((uint)signedResult);
            if (op.OE != 0)
            {
                bool overflow = signedResult > int.MaxValue || signedResult < int.MinValue;
                cpu.SPr[XER] = (cpu.SPr[XER] & ~XER_OV) | (overflow ? XER_OV | XER_SO : 0);
            }
            cpu.GPr[op.Rd].u32 = result;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_SUBF(Gekko cpu, ref ICacheEntry op)
        {
            uint a = cpu.GPr[op.Ra].u32;
            uint b = cpu.GPr[op.Rb].u32;
            uint carry = 1u;
            ulong wide = (ulong)~a + b + carry;
            uint result = (uint)wide;
            long signedResult = -(long)(int)a + (int)b + carry - 1;
            if (op.OE != 0)
            {
                bool overflow = signedResult > int.MaxValue || signedResult < int.MinValue;
                cpu.SPr[XER] = (cpu.SPr[XER] & ~XER_OV) | (overflow ? XER_OV | XER_SO : 0);
            }
            cpu.GPr[op.Rd].u32 = result;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_SUBFC(Gekko cpu, ref ICacheEntry op)
        {
            uint a = cpu.GPr[op.Ra].u32;
            uint b = cpu.GPr[op.Rb].u32;
            uint carry = 1u;
            ulong wide = (ulong)~a + b + carry;
            uint result = (uint)wide;
            long signedResult = -(long)(int)a + (int)b + carry - 1;
            cpu.SPr[XER] = (cpu.SPr[XER] & ~XER_CA) | (wide > uint.MaxValue ? XER_CA : 0);
            if (op.OE != 0)
            {
                bool overflow = signedResult > int.MaxValue || signedResult < int.MinValue;
                cpu.SPr[XER] = (cpu.SPr[XER] & ~XER_OV) | (overflow ? XER_OV | XER_SO : 0);
            }
            cpu.GPr[op.Rd].u32 = result;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_SUBFE(Gekko cpu, ref ICacheEntry op)
        {
            uint a = cpu.GPr[op.Ra].u32;
            uint b = cpu.GPr[op.Rb].u32;
            uint carry = ((cpu.SPr[XER] & XER_CA) != 0 ? 1u : 0u);
            ulong wide = (ulong)~a + b + carry;
            uint result = (uint)wide;
            long signedResult = -(long)(int)a + (int)b + carry - 1;
            cpu.SPr[XER] = (cpu.SPr[XER] & ~XER_CA) | (wide > uint.MaxValue ? XER_CA : 0);
            if (op.OE != 0)
            {
                bool overflow = signedResult > int.MaxValue || signedResult < int.MinValue;
                cpu.SPr[XER] = (cpu.SPr[XER] & ~XER_OV) | (overflow ? XER_OV | XER_SO : 0);
            }
            cpu.GPr[op.Rd].u32 = result;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_SUBFIC(Gekko cpu, ref ICacheEntry op)
        {
            uint a = cpu.GPr[op.Ra].u32;
            uint immediate = unchecked((uint)(int)op.Displacement);
            ulong wide = (ulong)~a + immediate + 1u;
            uint result = (uint)wide;
            cpu.SPr[XER] = (cpu.SPr[XER] & ~XER_CA) | (wide > uint.MaxValue ? XER_CA : 0);
            cpu.GPr[op.Rd].u32 = result;
            
            return 0;
        }

        public static int _ASM_SUBFME(Gekko cpu, ref ICacheEntry op)
        {
            uint a = cpu.GPr[op.Ra].u32;
            uint b = uint.MaxValue;
            uint carry = ((cpu.SPr[XER] & XER_CA) != 0 ? 1u : 0u);
            ulong wide = (ulong)~a + b + carry;
            uint result = (uint)wide;
            long signedResult = -(long)(int)a + (int)b + carry - 1;
            cpu.SPr[XER] = (cpu.SPr[XER] & ~XER_CA) | (wide > uint.MaxValue ? XER_CA : 0);
            if (op.OE != 0)
            {
                bool overflow = signedResult > int.MaxValue || signedResult < int.MinValue;
                cpu.SPr[XER] = (cpu.SPr[XER] & ~XER_OV) | (overflow ? XER_OV | XER_SO : 0);
            }
            cpu.GPr[op.Rd].u32 = result;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_SUBFZE(Gekko cpu, ref ICacheEntry op)
        {
            uint a = cpu.GPr[op.Ra].u32;
            uint b = 0u;
            uint carry = ((cpu.SPr[XER] & XER_CA) != 0 ? 1u : 0u);
            ulong wide = (ulong)~a + b + carry;
            uint result = (uint)wide;
            long signedResult = -(long)(int)a + (int)b + carry - 1;
            cpu.SPr[XER] = (cpu.SPr[XER] & ~XER_CA) | (wide > uint.MaxValue ? XER_CA : 0);
            if (op.OE != 0)
            {
                bool overflow = signedResult > int.MaxValue || signedResult < int.MinValue;
                cpu.SPr[XER] = (cpu.SPr[XER] & ~XER_OV) | (overflow ? XER_OV | XER_SO : 0);
            }
            cpu.GPr[op.Rd].u32 = result;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        //=================================================================== Logical operations, shifts, and rotates
        public static int _ASM_AND(Gekko cpu, ref ICacheEntry op)
        {
            uint a = cpu.GPr[op.Rd].u32;
            uint b = cpu.GPr[op.Rb].u32;
            uint result = a & b;
            cpu.GPr[op.Ra].u32 = result;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_ANDC(Gekko cpu, ref ICacheEntry op)
        {
            uint a = cpu.GPr[op.Rd].u32;
            uint b = cpu.GPr[op.Rb].u32;
            uint result = a & ~b;
            cpu.GPr[op.Ra].u32 = result;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_ANDIS_(Gekko cpu, ref ICacheEntry op)
        {
            uint immediate = (uint)op.Immediate << 16;
            uint result = cpu.GPr[op.Rd].u32 & immediate;
            cpu.GPr[op.Ra].u32 = result;
            *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_ANDI_(Gekko cpu, ref ICacheEntry op)
        {
            uint immediate = (uint)op.Immediate;
            uint result = cpu.GPr[op.Rd].u32 & immediate;
            cpu.GPr[op.Ra].u32 = result;
            *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_CNTLZW(Gekko cpu, ref ICacheEntry op)
        {
            uint result = (uint)BitOperations.LeadingZeroCount(cpu.GPr[op.Rd].u32);
            cpu.GPr[op.Ra].u32 = result;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_EQV(Gekko cpu, ref ICacheEntry op)
        {
            uint a = cpu.GPr[op.Rd].u32;
            uint b = cpu.GPr[op.Rb].u32;
            uint result = ~(a ^ b);
            cpu.GPr[op.Ra].u32 = result;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_EXTSB(Gekko cpu, ref ICacheEntry op)
        {
            uint result = unchecked((uint)(int)cpu.GPr[op.Rd].s8);
            cpu.GPr[op.Ra].u32 = result;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_EXTSH(Gekko cpu, ref ICacheEntry op)
        {
            uint result = unchecked((uint)(int)cpu.GPr[op.Rd].s16);
            cpu.GPr[op.Ra].u32 = result;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_NAND(Gekko cpu, ref ICacheEntry op)
        {
            uint a = cpu.GPr[op.Rd].u32;
            uint b = cpu.GPr[op.Rb].u32;
            uint result = ~(a & b);
            cpu.GPr[op.Ra].u32 = result;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_NOR(Gekko cpu, ref ICacheEntry op)
        {
            uint a = cpu.GPr[op.Rd].u32;
            uint b = cpu.GPr[op.Rb].u32;
            uint result = ~(a | b);
            cpu.GPr[op.Ra].u32 = result;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_OR(Gekko cpu, ref ICacheEntry op)
        {
            uint a = cpu.GPr[op.Rd].u32;
            uint b = cpu.GPr[op.Rb].u32;
            uint result = a | b;
            cpu.GPr[op.Ra].u32 = result;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_ORC(Gekko cpu, ref ICacheEntry op)
        {
            uint a = cpu.GPr[op.Rd].u32;
            uint b = cpu.GPr[op.Rb].u32;
            uint result = a | ~b;
            cpu.GPr[op.Ra].u32 = result;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_ORI(Gekko cpu, ref ICacheEntry op)
        {
            uint immediate = (uint)op.Immediate;
            uint result = cpu.GPr[op.Rd].u32 | immediate;
            cpu.GPr[op.Ra].u32 = result;
            
            return 0;
        }

        public static int _ASM_ORIS(Gekko cpu, ref ICacheEntry op)
        {
            uint immediate = (uint)op.Immediate << 16;
            uint result = cpu.GPr[op.Rd].u32 | immediate;
            cpu.GPr[op.Ra].u32 = result;
            
            return 0;
        }

        public static int _ASM_RLWIMI(Gekko cpu, ref ICacheEntry op)
        {
            uint source = cpu.GPr[op.Rd].u32;
            int shift = op.SH;
            uint mask = (uint.MaxValue >> op.MB) & (uint.MaxValue << (31 - op.ME));
            if (op.MB > op.ME)
                mask = (uint.MaxValue >> op.MB) | (uint.MaxValue << (31 - op.ME));
            uint result = BitOperations.RotateLeft(source, shift) & mask;
            result |= cpu.GPr[op.Ra].u32 & ~mask;
            cpu.GPr[op.Ra].u32 = result;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_RLWINM(Gekko cpu, ref ICacheEntry op)
        {
            uint source = cpu.GPr[op.Rd].u32;
            int shift = op.SH;
            uint mask = (uint.MaxValue >> op.MB) & (uint.MaxValue << (31 - op.ME));
            if (op.MB > op.ME)
                mask = (uint.MaxValue >> op.MB) | (uint.MaxValue << (31 - op.ME));
            uint result = BitOperations.RotateLeft(source, shift) & mask;
            cpu.GPr[op.Ra].u32 = result;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_RLWNM(Gekko cpu, ref ICacheEntry op)
        {
            uint source = cpu.GPr[op.Rd].u32;
            int shift = (int)(cpu.GPr[op.Rb].u32 & 31);
            uint mask = (uint.MaxValue >> op.MB) & (uint.MaxValue << (31 - op.ME));
            if (op.MB > op.ME)
                mask = (uint.MaxValue >> op.MB) | (uint.MaxValue << (31 - op.ME));
            uint result = BitOperations.RotateLeft(source, shift) & mask;
            cpu.GPr[op.Ra].u32 = result;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_SLW(Gekko cpu, ref ICacheEntry op)
        {
            uint source = cpu.GPr[op.Rd].u32;
            int shift = (int)(cpu.GPr[op.Rb].u32 & 63);
            uint result = shift >= 32 ? 0 : source << shift;
            cpu.GPr[op.Ra].u32 = result;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_SRAW(Gekko cpu, ref ICacheEntry op)
        {
            uint source = cpu.GPr[op.Rd].u32;
            int shift = (int)(cpu.GPr[op.Rb].u32 & 63);
            uint result = unchecked((uint)((int)source >> Math.Min(shift, 31)));
            bool carry = (int)source < 0 && shift != 0 && (shift >= 32 || (source & (uint.MaxValue >> (32 - shift))) != 0);
            cpu.SPr[XER] = (cpu.SPr[XER] & ~XER_CA) | (carry ? XER_CA : 0);
            cpu.GPr[op.Ra].u32 = result;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_SRAWI(Gekko cpu, ref ICacheEntry op)
        {
            uint source = cpu.GPr[op.Rd].u32;
            int shift = op.SH;
            uint result = unchecked((uint)((int)source >> Math.Min(shift, 31)));
            bool carry = (int)source < 0 && shift != 0 && (shift >= 32 || (source & (uint.MaxValue >> (32 - shift))) != 0);
            cpu.SPr[XER] = (cpu.SPr[XER] & ~XER_CA) | (carry ? XER_CA : 0);
            cpu.GPr[op.Ra].u32 = result;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_SRW(Gekko cpu, ref ICacheEntry op)
        {
            uint source = cpu.GPr[op.Rd].u32;
            int shift = (int)(cpu.GPr[op.Rb].u32 & 63);
            uint result = shift >= 32 ? 0 : source >> shift;
            cpu.GPr[op.Ra].u32 = result;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_XOR(Gekko cpu, ref ICacheEntry op)
        {
            uint a = cpu.GPr[op.Rd].u32;
            uint b = cpu.GPr[op.Rb].u32;
            uint result = a ^ b;
            cpu.GPr[op.Ra].u32 = result;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | ((result == 0 ? 2u : (int)result < 0 ? 8u : 4u) << 28) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_XORI(Gekko cpu, ref ICacheEntry op)
        {
            uint immediate = (uint)op.Immediate;
            uint result = cpu.GPr[op.Rd].u32 ^ immediate;
            cpu.GPr[op.Ra].u32 = result;
            
            return 0;
        }

        public static int _ASM_XORIS(Gekko cpu, ref ICacheEntry op)
        {
            uint immediate = (uint)op.Immediate << 16;
            uint result = cpu.GPr[op.Rd].u32 ^ immediate;
            cpu.GPr[op.Ra].u32 = result;
            
            return 0;
        }

        //=================================================================== Comparison and condition registers
        public static int _ASM_CMP(Gekko cpu, ref ICacheEntry op)
        {
            if ((op.Rd & 1) != 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            int a = cpu.GPr[op.Ra].s32;
            int b = cpu.GPr[op.Rb].s32;
            uint field = (a < b ? 8u : a > b ? 4u : 2u) | (cpu.SPr[XER] >> 31);
            int shift = 28 - (op.Rd >> 2) * 4;
            *cpu.CR = (*cpu.CR & ~(15u << shift)) | (field << shift);
            return 0;
        }

        public static int _ASM_CMPI(Gekko cpu, ref ICacheEntry op)
        {
            if ((op.Rd & 1) != 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            int a = cpu.GPr[op.Ra].s32;
            int b = op.Displacement;
            uint field = (a < b ? 8u : a > b ? 4u : 2u) | (cpu.SPr[XER] >> 31);
            int shift = 28 - (op.Rd >> 2) * 4;
            *cpu.CR = (*cpu.CR & ~(15u << shift)) | (field << shift);
            return 0;
        }

        public static int _ASM_CMPL(Gekko cpu, ref ICacheEntry op)
        {
            if ((op.Rd & 1) != 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            uint a = cpu.GPr[op.Ra].u32;
            uint b = cpu.GPr[op.Rb].u32;
            uint field = (a < b ? 8u : a > b ? 4u : 2u) | (cpu.SPr[XER] >> 31);
            int shift = 28 - (op.Rd >> 2) * 4;
            *cpu.CR = (*cpu.CR & ~(15u << shift)) | (field << shift);
            return 0;
        }

        public static int _ASM_CMPLI(Gekko cpu, ref ICacheEntry op)
        {
            if ((op.Rd & 1) != 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            uint a = cpu.GPr[op.Ra].u32;
            uint b = op.Immediate;
            uint field = (a < b ? 8u : a > b ? 4u : 2u) | (cpu.SPr[XER] >> 31);
            int shift = 28 - (op.Rd >> 2) * 4;
            *cpu.CR = (*cpu.CR & ~(15u << shift)) | (field << shift);
            return 0;
        }

        public static int _ASM_CRAND(Gekko cpu, ref ICacheEntry op)
        {
            uint a = (*cpu.CR >> (31 - op.Ra)) & 1;
            uint b = (*cpu.CR >> (31 - op.Rb)) & 1;
            uint result = (a & b) & 1;
            uint mask = 1u << (31 - op.Rd);
            *cpu.CR = (*cpu.CR & ~mask) | (result << (31 - op.Rd));
            return 0;
        }

        public static int _ASM_CRANDC(Gekko cpu, ref ICacheEntry op)
        {
            uint a = (*cpu.CR >> (31 - op.Ra)) & 1;
            uint b = (*cpu.CR >> (31 - op.Rb)) & 1;
            uint result = (a & ~b) & 1;
            uint mask = 1u << (31 - op.Rd);
            *cpu.CR = (*cpu.CR & ~mask) | (result << (31 - op.Rd));
            return 0;
        }

        public static int _ASM_CREQV(Gekko cpu, ref ICacheEntry op)
        {
            uint a = (*cpu.CR >> (31 - op.Ra)) & 1;
            uint b = (*cpu.CR >> (31 - op.Rb)) & 1;
            uint result = (~(a ^ b)) & 1;
            uint mask = 1u << (31 - op.Rd);
            *cpu.CR = (*cpu.CR & ~mask) | (result << (31 - op.Rd));
            return 0;
        }

        public static int _ASM_CRNAND(Gekko cpu, ref ICacheEntry op)
        {
            uint a = (*cpu.CR >> (31 - op.Ra)) & 1;
            uint b = (*cpu.CR >> (31 - op.Rb)) & 1;
            uint result = (~(a & b)) & 1;
            uint mask = 1u << (31 - op.Rd);
            *cpu.CR = (*cpu.CR & ~mask) | (result << (31 - op.Rd));
            return 0;
        }

        public static int _ASM_CRNOR(Gekko cpu, ref ICacheEntry op)
        {
            uint a = (*cpu.CR >> (31 - op.Ra)) & 1;
            uint b = (*cpu.CR >> (31 - op.Rb)) & 1;
            uint result = (~(a | b)) & 1;
            uint mask = 1u << (31 - op.Rd);
            *cpu.CR = (*cpu.CR & ~mask) | (result << (31 - op.Rd));
            return 0;
        }

        public static int _ASM_CROR(Gekko cpu, ref ICacheEntry op)
        {
            uint a = (*cpu.CR >> (31 - op.Ra)) & 1;
            uint b = (*cpu.CR >> (31 - op.Rb)) & 1;
            uint result = (a | b) & 1;
            uint mask = 1u << (31 - op.Rd);
            *cpu.CR = (*cpu.CR & ~mask) | (result << (31 - op.Rd));
            return 0;
        }

        public static int _ASM_CRORC(Gekko cpu, ref ICacheEntry op)
        {
            uint a = (*cpu.CR >> (31 - op.Ra)) & 1;
            uint b = (*cpu.CR >> (31 - op.Rb)) & 1;
            uint result = (a | ~b) & 1;
            uint mask = 1u << (31 - op.Rd);
            *cpu.CR = (*cpu.CR & ~mask) | (result << (31 - op.Rd));
            return 0;
        }

        public static int _ASM_CRXOR(Gekko cpu, ref ICacheEntry op)
        {
            uint a = (*cpu.CR >> (31 - op.Ra)) & 1;
            uint b = (*cpu.CR >> (31 - op.Rb)) & 1;
            uint result = (a ^ b) & 1;
            uint mask = 1u << (31 - op.Rd);
            *cpu.CR = (*cpu.CR & ~mask) | (result << (31 - op.Rd));
            return 0;
        }

        public static int _ASM_MCRF(Gekko cpu, ref ICacheEntry op)
        {
            int destination = 28 - (op.Rd >> 2) * 4;
            int source = 28 - (op.Ra >> 2) * 4;
            uint field = (*cpu.CR >> source) & 15;
            *cpu.CR = (*cpu.CR & ~(15u << destination)) | (field << destination);
            return 0;
        }

        public static int _ASM_MCRXR(Gekko cpu, ref ICacheEntry op)
        {
            int shift = 28 - (op.Rd >> 2) * 4;
            *cpu.CR = (*cpu.CR & ~(15u << shift)) | ((cpu.SPr[XER] >> 28) << shift);
            cpu.SPr[XER] &= 0x0FFFFFFF;
            return 0;
        }

        public static int _ASM_MFCR(Gekko cpu, ref ICacheEntry op)
        {
            cpu.GPr[op.Rd].u32 = *cpu.CR;
            return 0;
        }

        public static int _ASM_MTCRF(Gekko cpu, ref ICacheEntry op)
        {
            uint fields = (uint)(((op.Ra & 15) << 4) | (op.Rb >> 1));
            uint mask = 0;
            for (int field = 0; field < 8; field++)
                if ((fields & (1u << field)) != 0)
                    mask |= 15u << (field * 4);
            *cpu.CR = (*cpu.CR & ~mask) | (cpu.GPr[op.Rd].u32 & mask);
            return 0;
        }

        //=================================================================== Branches
        public static int _ASM_B(Gekko cpu, ref ICacheEntry op)
        {
            cpu.runState->BranchInstruction = true;
            uint address = cpu.runState->BaseAddress + (cpu.runState->GlobalIndex << 2);
            uint displacement = unchecked((uint)((int)(op.BranchOffset << 6) >> 6));
            if (op.LK != 0)
                cpu.SPr[LR] = address + 4;
            uint target = (op.AA != 0 ? 0 : address) + displacement;
            cpu.runState->GlobalIndex = (target - cpu.runState->BaseAddress) >> 2;
            cpu.runState->BranchTaken = true;
            return 0;
        }

        public static int _ASM_BC(Gekko cpu, ref ICacheEntry op)
        {
            cpu.runState->BranchInstruction = true;
            uint address = cpu.runState->BaseAddress + (cpu.runState->GlobalIndex << 2);
            uint target = (op.AA != 0 ? 0 : address) + unchecked((uint)(op.Displacement & ~3));
            if ((op.BO & 4) == 0)
                cpu.SPr[CTR]--;
            bool counter = (op.BO & 4) != 0 || ((cpu.SPr[CTR] != 0) ^ ((op.BO & 2) != 0));
            bool condition = (op.BO & 16) != 0 || (((*cpu.CR >> (31 - op.BI)) & 1) == ((op.BO >> 3) & 1));
            if (op.LK != 0)
                cpu.SPr[LR] = address + 4;
            if (counter && condition)
            {
                cpu.runState->GlobalIndex = (target - cpu.runState->BaseAddress) >> 2;
                cpu.runState->BranchTaken = true;
            }
            return 0;
        }

        public static int _ASM_BCCTR(Gekko cpu, ref ICacheEntry op)
        {
            cpu.runState->BranchInstruction = true;
            if ((op.BO & 4) == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            uint address = cpu.runState->BaseAddress + (cpu.runState->GlobalIndex << 2);
            uint target = cpu.SPr[CTR] & ~3u;
            bool counter = true;
            bool condition = (op.BO & 16) != 0 || (((*cpu.CR >> (31 - op.BI)) & 1) == ((op.BO >> 3) & 1));
            if (op.LK != 0)
                cpu.SPr[LR] = address + 4;
            if (counter && condition)
            {
                cpu.runState->GlobalIndex = (target - cpu.runState->BaseAddress) >> 2;
                cpu.runState->BranchTaken = true;
            }
            return 0;
        }

        public static int _ASM_BCLR(Gekko cpu, ref ICacheEntry op)
        {
            cpu.runState->BranchInstruction = true;
            uint address = cpu.runState->BaseAddress + (cpu.runState->GlobalIndex << 2);
            uint target = cpu.SPr[LR] & ~3u;
            if ((op.BO & 4) == 0)
                cpu.SPr[CTR]--;
            bool counter = (op.BO & 4) != 0 || ((cpu.SPr[CTR] != 0) ^ ((op.BO & 2) != 0));
            bool condition = (op.BO & 16) != 0 || (((*cpu.CR >> (31 - op.BI)) & 1) == ((op.BO >> 3) & 1));
            if (op.LK != 0)
                cpu.SPr[LR] = address + 4;
            if (counter && condition)
            {
                cpu.runState->GlobalIndex = (target - cpu.runState->BaseAddress) >> 2;
                cpu.runState->BranchTaken = true;
            }
            return 0;
        }

        public static int _ASM_RFI(Gekko cpu, ref ICacheEntry op)
        {
            cpu.runState->SuppressTrace = true;
            if ((*cpu.MSR & 0x4000) != 0)
            {
                cpu.runState->ExceptionCause = 0x00040000;
                return EXC_Program;
            }
            uint restored = (*cpu.MSR & ~0x87C0FFFFu) | (cpu.SPr[SRR1] & 0x87C0FFFFu);
            *cpu.MSR = restored;
            cpu.tlb.SelectDataMap();
            cpu.runState->GlobalIndex = ((cpu.SPr[SRR0] & ~3u) - cpu.runState->BaseAddress) >> 2;
            cpu.runState->BranchTaken = true;
            cpu.runState->InException = false;
            cpu.runState->ClearReservation();
            cpu.runState->MappingValid = false;
            // Selecting a different address-space mode never invalidates the
            // physical map or the retained translated mappings.
            return 0;
        }

        //=================================================================== Integer loads and stores
        public static int _ASM_ECIWX(Gekko cpu, ref ICacheEntry op)
        {
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32;
            if ((cpu.SPr[282] & 0x80000000) == 0)
            {
                cpu.SPr[DAR] = address;
                cpu.SPr[DSISR] = 0x00100000;
                return EXC_DSI;
            }
            if ((address & 3) != 0)
            {
                cpu.SPr[DAR] = address;
                cpu.SPr[DSISR] = 0;
                return EXC_Alignment;
            }
            int result = cpu.tlb.Translate(address, false, false, out TLB.MapEntry memory, out uint offset);
            if (result != 0)
                return result;
            cpu.LastError = "ECIWX requires the external-control device bus.";
            return HardwareUnavailable;
        }

        public static int _ASM_ECOWX(Gekko cpu, ref ICacheEntry op)
        {
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32;
            if ((cpu.SPr[282] & 0x80000000) == 0)
            {
                cpu.SPr[DAR] = address;
                cpu.SPr[DSISR] = 0x02100000;
                return EXC_DSI;
            }
            if ((address & 3) != 0)
            {
                cpu.SPr[DAR] = address;
                cpu.SPr[DSISR] = 0x02000000;
                return EXC_Alignment;
            }
            int result = cpu.tlb.Translate(address, true, false, out TLB.MapEntry memory, out uint offset);
            if (result != 0)
                return result;
            cpu.LastError = "ECOWX requires the external-control device bus.";
            return HardwareUnavailable;
        }

        public static int _ASM_LBZ(Gekko cpu, ref ICacheEntry op)
        {
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + unchecked((uint)(int)op.Displacement);
            int result = cpu.tlb.TLB_Read_GEKKO(cpu, address, op.Rd, 8);
            return result;
        }

        public static int _ASM_LBZU(Gekko cpu, ref ICacheEntry op)
        {
            if (op.Ra == 0 || op.Ra == op.Rd)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + unchecked((uint)(int)op.Displacement);
            int result = cpu.tlb.TLB_Read_GEKKO(cpu, address, op.Rd, 8);
            if (result == 0)
                cpu.GPr[op.Ra].u32 = address;
            return result;
        }

        public static int _ASM_LBZUX(Gekko cpu, ref ICacheEntry op)
        {
            if (op.Ra == 0 || op.Ra == op.Rd)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32;
            int result = cpu.tlb.TLB_Read_GEKKO(cpu, address, op.Rd, 8);
            if (result == 0)
                cpu.GPr[op.Ra].u32 = address;
            return result;
        }

        public static int _ASM_LBZX(Gekko cpu, ref ICacheEntry op)
        {
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32;
            int result = cpu.tlb.TLB_Read_GEKKO(cpu, address, op.Rd, 8);
            return result;
        }

        public static int _ASM_LHA(Gekko cpu, ref ICacheEntry op)
        {
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + unchecked((uint)(int)op.Displacement);
            int result = cpu.tlb.TLB_Read_GEKKO(cpu, address, op.Rd, (address & 1) == 0 ? 16 : -16);
            if (result == 0) cpu.GPr[op.Rd].s32 = (short)cpu.GPr[op.Rd].u32;
            return result;
        }

        public static int _ASM_LHAU(Gekko cpu, ref ICacheEntry op)
        {
            if (op.Ra == 0 || op.Ra == op.Rd)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + unchecked((uint)(int)op.Displacement);
            int result = cpu.tlb.TLB_Read_GEKKO(cpu, address, op.Rd, (address & 1) == 0 ? 16 : -16);
            if (result == 0) cpu.GPr[op.Rd].s32 = (short)cpu.GPr[op.Rd].u32;
            if (result == 0)
                cpu.GPr[op.Ra].u32 = address;
            return result;
        }

        public static int _ASM_LHAUX(Gekko cpu, ref ICacheEntry op)
        {
            if (op.Ra == 0 || op.Ra == op.Rd)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            uint address = cpu.GPr[op.Ra].u32 + cpu.GPr[op.Rb].u32;
            int result = cpu.tlb.TLB_Read_GEKKO(cpu, address, op.Rd, (address & 1) == 0 ? 16 : -16);
            if (result == 0) cpu.GPr[op.Rd].s32 = (short)cpu.GPr[op.Rd].u32;
            if (result == 0)
                cpu.GPr[op.Ra].u32 = address;
            return result;
        }

        public static int _ASM_LHAX(Gekko cpu, ref ICacheEntry op)
        {
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32;
            int result = cpu.tlb.TLB_Read_GEKKO(cpu, address, op.Rd, (address & 1) == 0 ? 16 : -16);
            if (result == 0) cpu.GPr[op.Rd].s32 = (short)cpu.GPr[op.Rd].u32;
            return result;
        }

        public static int _ASM_LHBRX(Gekko cpu, ref ICacheEntry op)
        {
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32;
            int result = cpu.tlb.TLB_Read_GEKKO(cpu, address, op.Rd, 61);
            return result;
        }

        public static int _ASM_LHZ(Gekko cpu, ref ICacheEntry op)
        {
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + unchecked((uint)(int)op.Displacement);
            int result = cpu.tlb.TLB_Read_GEKKO(cpu, address, op.Rd, (address & 1) == 0 ? 17 : -16);
            return result;
        }

        public static int _ASM_LHZU(Gekko cpu, ref ICacheEntry op)
        {
            if (op.Ra == 0 || op.Ra == op.Rd)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + unchecked((uint)(int)op.Displacement);
            int result = cpu.tlb.TLB_Read_GEKKO(cpu, address, op.Rd, (address & 1) == 0 ? 17 : -16);
            if (result == 0)
                cpu.GPr[op.Ra].u32 = address;
            return result;
        }

        public static int _ASM_LHZUX(Gekko cpu, ref ICacheEntry op)
        {
            if (op.Ra == 0 || op.Ra == op.Rd)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32;
            int result = cpu.tlb.TLB_Read_GEKKO(cpu, address, op.Rd, (address & 1) == 0 ? 17 : -16);
            if (result == 0)
                cpu.GPr[op.Ra].u32 = address;
            return result;
        }

        public static int _ASM_LHZX(Gekko cpu, ref ICacheEntry op)
        {
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32;
            int result = cpu.tlb.TLB_Read_GEKKO(cpu, address, op.Rd, (address & 1) == 0 ? 17 : -16);
            return result;
        }

        public static int _ASM_LMW(Gekko cpu, ref ICacheEntry op)
        {
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + unchecked((uint)(int)op.Displacement);
            if ((address & 3) != 0)
            {
                cpu.SPr[DAR] = address;
                cpu.SPr[DSISR] = 0;
                return EXC_Alignment;
            }

            int register = op.Rd;
            while (register < 32)
            {
                // One translation for the remaining words in this page. A
                // following page is resolved before its first register write.
                ref TLB.MapEntry cached = ref cpu.tlb.readMap[address >> 12];
                TLB.MapEntry memory;
                uint offset;
                if (cached.mem32 != null &&
                    (cpu.tlb.dataMapTag == 0 ? (cached.flags & TLB.FLAG_SLOW) == 0 : (cached.flags & ~4u) == cpu.tlb.dataMapTag))
                {
                    memory = cached;
                    offset = address - cached.vBase;
                }
                else
                {
                    int translated = cpu.tlb.Translate(address, false, false, out memory, out offset,
                        Math.Min((32 - register) * 4, (int)(0x1000u - (address & 0xFFF))));
                    if (translated != 0) return translated;
                }
                int words = Math.Min(32 - register, (int)((0x1000u - (address & 0xFFF)) >> 2));
                if (memory.ramType == TLB.RAM_TYPE_HW)
                {
                    for (int i = 0; i < words; i++, register++, address += 4)
                    {
                        int result = cpu.tlb.TLB_Read_GEKKO(cpu, address, register, 32);
                        if (result != 0) return result;
                    }
                }
                else
                {
                    uint* source = memory.mem32 + (offset >> 2);
                    for (int i = 0; i < words; i++, register++, address += 4)
                        cpu.GPr[register].u32 = source[i];
                }
            }
            return 0;
        }

        public static int _ASM_LSWI(Gekko cpu, ref ICacheEntry op)
        {
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32);
            int count = op.Rb == 0 ? 32 : op.Rb;
            return cpu.tlb.TLB_Read_String(cpu, address, op.Rd, count);
        }

        public static int _ASM_LSWX(Gekko cpu, ref ICacheEntry op)
        {
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32;
            int count = (int)(cpu.SPr[XER] & 127);
            return cpu.tlb.TLB_Read_String(cpu, address, op.Rd, count);
        }

        public static int _ASM_LWARX(Gekko cpu, ref ICacheEntry op)
        {
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32;

            if ((address & 3) != 0)
            {
                cpu.SPr[DAR] = address;
                cpu.SPr[DSISR] = 0;
                return EXC_Alignment;
            }            int result = cpu.tlb.TLB_Read_GEKKO(cpu, address, op.Rd, 32);
            if (result != 0)
                return result;
            // Load-reserve must use the same physical/translated bank as the
            // successful load, not a stale translated entry when DR is disabled.
            TLB.MapEntry memory = (*cpu.MSR & 0x10) == 0
                ? cpu.tlb.PhysicalEntry(address >> 12)
                : cpu.tlb.table[address >> 12];
            cpu.runState->SetReservation((memory.pBase + address - memory.vBase) & ~31u);
            return 0;
        }

        public static int _ASM_LWBRX(Gekko cpu, ref ICacheEntry op)
        {
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32;
            int result = cpu.tlb.TLB_Read_GEKKO(cpu, address, op.Rd, 23);
            return result;
        }

        public static int _ASM_LWZ(Gekko cpu, ref ICacheEntry op)
        {
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + unchecked((uint)(int)op.Displacement);
            int result = cpu.tlb.TLB_Read_GEKKO(cpu, address, op.Rd, (address & 3) == 0 ? 32 : -32);
            return result;
        }

        public static int _ASM_LWZU(Gekko cpu, ref ICacheEntry op)
        {
            if (op.Ra == 0 || op.Ra == op.Rd)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + unchecked((uint)(int)op.Displacement);
            int result = cpu.tlb.TLB_Read_GEKKO(cpu, address, op.Rd, (address & 3) == 0 ? 32 : -32);
            if (result == 0)
                cpu.GPr[op.Ra].u32 = address;
            return result;
        }

        public static int _ASM_LWZUX(Gekko cpu, ref ICacheEntry op)
        {
            if (op.Ra == 0 || op.Ra == op.Rd)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32;
            int result = cpu.tlb.TLB_Read_GEKKO(cpu, address, op.Rd, (address & 3) == 0 ? 32 : -32);
            if (result == 0)
                cpu.GPr[op.Ra].u32 = address;
            return result;
        }

        public static int _ASM_LWZX(Gekko cpu, ref ICacheEntry op)
        {
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32;
            int result = cpu.tlb.TLB_Read_GEKKO(cpu, address, op.Rd, (address & 3) == 0 ? 32 : -32);
            return result;
        }

        public static int _ASM_STB(Gekko cpu, ref ICacheEntry op)
        {
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + unchecked((uint)(int)op.Displacement);
            int result = cpu.tlb.TLB_Write_GEKKO(cpu, address, op.Rd, 8);
            return result;
        }

        public static int _ASM_STBU(Gekko cpu, ref ICacheEntry op)
        {
            if (op.Ra == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + unchecked((uint)(int)op.Displacement);
            int result = cpu.tlb.TLB_Write_GEKKO(cpu, address, op.Rd, 8);
            if (result == 0)
                cpu.GPr[op.Ra].u32 = address;
            return result;
        }

        public static int _ASM_STBUX(Gekko cpu, ref ICacheEntry op)
        {
            if (op.Ra == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32;
            int result = cpu.tlb.TLB_Write_GEKKO(cpu, address, op.Rd, 8);
            if (result == 0)
                cpu.GPr[op.Ra].u32 = address;
            return result;
        }

        public static int _ASM_STBX(Gekko cpu, ref ICacheEntry op)
        {
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32;
            int result = cpu.tlb.TLB_Write_GEKKO(cpu, address, op.Rd, 8);
            return result;
        }

        public static int _ASM_STH(Gekko cpu, ref ICacheEntry op)
        {
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + unchecked((uint)(int)op.Displacement);
            int result = cpu.tlb.TLB_Write_GEKKO(cpu, address, op.Rd, (address & 1) == 0 ? 16 : -16);
            return result;
        }

        public static int _ASM_STHBRX(Gekko cpu, ref ICacheEntry op)
        {
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32;
            int result = cpu.tlb.TLB_Write_GEKKO(cpu, address, op.Rd, 61);
            return result;
        }

        public static int _ASM_STHU(Gekko cpu, ref ICacheEntry op)
        {
            if (op.Ra == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + unchecked((uint)(int)op.Displacement);
            int result = cpu.tlb.TLB_Write_GEKKO(cpu, address, op.Rd, (address & 1) == 0 ? 16 : -16);
            if (result == 0)
                cpu.GPr[op.Ra].u32 = address;
            return result;
        }

        public static int _ASM_STHUX(Gekko cpu, ref ICacheEntry op)
        {
            if (op.Ra == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            uint address = cpu.GPr[op.Ra].u32 + cpu.GPr[op.Rb].u32;
            int result = cpu.tlb.TLB_Write_GEKKO(cpu, address, op.Rd, (address & 1) == 0 ? 16 : -16);
            if (result == 0)
                cpu.GPr[op.Ra].u32 = address;
            return result;
        }

        public static int _ASM_STHX(Gekko cpu, ref ICacheEntry op)
        {
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32;
            int result = cpu.tlb.TLB_Write_GEKKO(cpu, address, op.Rd, (address & 1) == 0 ? 16 : -16);
            return result;
        }

        public static int _ASM_STMW(Gekko cpu, ref ICacheEntry op)
        {
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + unchecked((uint)(int)op.Displacement);
            if ((address & 3) != 0)
            {
                cpu.SPr[DAR] = address;
                cpu.SPr[DSISR] = 0x02000000;
                return EXC_Alignment;
            }

            int register = op.Rd;
            while (register < 32)
            {
                // Preserve partial completion at guest page boundaries and
                // route hardware-register stores through their real handlers.
                ref TLB.MapEntry cached = ref cpu.tlb.storeMap[address >> 12];
                TLB.MapEntry memory;
                uint offset;
                if (cached.mem32 != null &&
                    (cpu.tlb.dataMapTag == 0 ? (cached.flags & (4 | TLB.FLAG_SLOW)) == 0 :
                        (cached.flags & ~4u) == cpu.tlb.dataMapTag))
                {
                    memory = cached;
                    offset = address - cached.vBase;
                }
                else
                {
                    int translated = cpu.tlb.Translate(address, true, false, out memory, out offset,
                        Math.Min((32 - register) * 4, (int)(0x1000u - (address & 0xFFF))));
                    if (translated != 0) return translated;
                }
                int words = Math.Min(32 - register, (int)((0x1000u - (address & 0xFFF)) >> 2));
                if (memory.ramType == TLB.RAM_TYPE_HW)
                {
                    for (int i = 0; i < words; i++, register++, address += 4)
                    {
                        int result = cpu.tlb.TLB_Write_GEKKO(cpu, address, register, 32);
                        if (result != 0) return result;
                    }
                }
                else
                {
                    uint* destination = memory.mem32 + (offset >> 2);
                    for (int i = 0; i < words; i++, register++, address += 4)
                    {
                        destination[i] = cpu.GPr[register].u32;
                        if (cpu.runState->ReservationValid &&
                            ((memory.pBase + offset + (uint)(i * 4)) & ~31u) == cpu.runState->ReservationAddress)
                            cpu.runState->ClearReservation();
                    }
                    if (memory.backingIndex == 0)
                        RAM.GX_RAM_PAGE_STAMP[offset >> 12] = RAM.GX_RAM_WRITE_EPOCH;
                }
            }
            return 0;
        }

        public static int _ASM_STSWI(Gekko cpu, ref ICacheEntry op)
        {
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32);
            int count = op.Rb == 0 ? 32 : op.Rb;
            return cpu.tlb.TLB_Write_String(cpu, address, op.Rd, count);
        }

        public static int _ASM_STSWX(Gekko cpu, ref ICacheEntry op)
        {
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32;
            int count = (int)(cpu.SPr[XER] & 127);
            return cpu.tlb.TLB_Write_String(cpu, address, op.Rd, count);
        }

        public static int _ASM_STW(Gekko cpu, ref ICacheEntry op)
        {
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + unchecked((uint)(int)op.Displacement);
            int result = cpu.tlb.TLB_Write_GEKKO(cpu, address, op.Rd, (address & 3) == 0 ? 32 : -32);
            return result;
        }

        public static int _ASM_STWBRX(Gekko cpu, ref ICacheEntry op)
        {
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32;
            int result = cpu.tlb.TLB_Write_GEKKO(cpu, address, op.Rd, 23);
            return result;
        }

        public static int _ASM_STWCX_(Gekko cpu, ref ICacheEntry op)
        {
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32;
            if ((address & 3) != 0)
            {
                cpu.SPr[DAR] = address;
                cpu.SPr[DSISR] = 0x02000000;
                return EXC_Alignment;
            }
            int result = cpu.tlb.Translate(address, true, false, out TLB.MapEntry memory, out uint offset);
            if (result != 0)
                return result;
            bool success = cpu.runState->ReservationValid && ((memory.pBase + offset) & ~31u) == cpu.runState->ReservationAddress;
            if (success)
            {
                result = cpu.tlb.TLB_Write_GEKKO(cpu, address, op.Rd, 32);
                if (result != 0)
                    return result; // In-flight MMIO must not consume the reservation.
            }
            cpu.runState->ClearReservation();
            *cpu.CR = (*cpu.CR & 0x0FFFFFFF) | (success ? 0x20000000u : 0) | ((cpu.SPr[XER] & XER_SO) >> 3);
            return 0;
        }

        public static int _ASM_STWU(Gekko cpu, ref ICacheEntry op)
        {
            if (op.Ra == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + unchecked((uint)(int)op.Displacement);
            int result = cpu.tlb.TLB_Write_GEKKO(cpu, address, op.Rd, (address & 3) == 0 ? 32 : -32);
            if (result == 0)
                cpu.GPr[op.Ra].u32 = address;
            return result;
        }

        public static int _ASM_STWUX(Gekko cpu, ref ICacheEntry op)
        {
            if (op.Ra == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32;
            int result = cpu.tlb.TLB_Write_GEKKO(cpu, address, op.Rd, (address & 3) == 0 ? 32 : -32);
            if (result == 0)
                cpu.GPr[op.Ra].u32 = address;
            return result;
        }

        public static int _ASM_STWX(Gekko cpu, ref ICacheEntry op)
        {
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32;
            int result = cpu.tlb.TLB_Write_GEKKO(cpu, address, op.Rd, (address & 3) == 0 ? 32 : -32);
            return result;
        }

        //=================================================================== Processor registers and synchronization
        public static int _ASM_EIEIO(Gekko cpu, ref ICacheEntry op)
        {
            // Loads and stores retire in program order.
            return 0;
        }

        public static int _ASM_ISYNC(Gekko cpu, ref ICacheEntry op)
        {
            cpu.runState->SuppressTrace = true;
            cpu.runState->MappingValid = false;
            // Execution is synchronous; no guest cache contents are maintained.
            return 0;
        }

        public static int _ASM_MFMSR(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x4000) != 0)
            {
                cpu.runState->ExceptionCause = 0x00040000;
                return EXC_Program;
            }
            cpu.GPr[op.Rd].u32 = *cpu.MSR;
            return 0;
        }

        public static int _ASM_MFSPR(Gekko cpu, ref ICacheEntry op)
        {
            if ((op.SPR & 16) != 0 && (*cpu.MSR & 0x4000) != 0)
            {
                cpu.runState->ExceptionCause = 0x00040000;
                return EXC_Program;
            }
            switch (op.SPR)
            {
                case 268: cpu.GPr[op.Rd].u32 = (uint)cpu.runState->TimeBase; break;
                case 269: cpu.GPr[op.Rd].u32 = (uint)(cpu.runState->TimeBase >> 32); break;
                default: cpu.GPr[op.Rd].u32 = cpu.SPr[op.SPR]; break;
            }
            return 0;
        }

        public static int _ASM_MFSR(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x4000) != 0)
            {
                cpu.runState->ExceptionCause = 0x00040000;
                return EXC_Program;
            }
            cpu.GPr[op.Rd].u32 = cpu.SR[op.Ra & 15];
            return 0;
        }

        public static int _ASM_MFSRIN(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x4000) != 0)
            {
                cpu.runState->ExceptionCause = 0x00040000;
                return EXC_Program;
            }
            cpu.GPr[op.Rd].u32 = cpu.SR[cpu.GPr[op.Rb].u32 >> 28];
            return 0;
        }

        public static int _ASM_MFTB(Gekko cpu, ref ICacheEntry op)
        {
            switch (op.SPR)
            {
                case 268: cpu.GPr[op.Rd].u32 = (uint)cpu.runState->TimeBase; break;
                case 269: cpu.GPr[op.Rd].u32 = (uint)(cpu.runState->TimeBase >> 32); break;
                default:
                    cpu.runState->ExceptionCause = 0x00080000;
                    return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_MTMSR(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x4000) != 0)
            {
                cpu.runState->ExceptionCause = 0x00040000;
                return EXC_Program;
            }
            uint changed = *cpu.MSR ^ cpu.GPr[op.Rd].u32;
            *cpu.MSR = cpu.GPr[op.Rd].u32;
            if ((changed & 0x4010) != 0) cpu.tlb.SelectDataMap();
            // DR/IR choose the prebuilt physical bank or translated cache;
            // PR is validated on each cached page. No array invalidation.
            if ((changed & 0x4020) != 0)
                cpu.runState->MappingValid = false;
            return 0;
        }

        public static int _ASM_MTSPR(Gekko cpu, ref ICacheEntry op)
        {
            if ((op.SPR & 16) != 0 && (*cpu.MSR & 0x4000) != 0)
            {
                cpu.runState->ExceptionCause = 0x00040000;
                return EXC_Program;
            }
            uint value = cpu.GPr[op.Rd].u32;
            switch (op.SPR)
            {
                case XER:
                    cpu.SPr[XER] = value & 0xE000007F;
                    break;
                case DEC:
                    if ((int)value < 0 && (int)cpu.SPr[DEC] >= 0)
                        cpu.runState->DecrementerPending = true;
                    cpu.SPr[DEC] = value;
                    break;
                case 284: // TBL write alias.
                    cpu.runState->TimeBase = (cpu.runState->TimeBase & 0xFFFFFFFF00000000) | value;
                    break;
                case 285: // TBU write alias.
                    cpu.runState->TimeBase = (cpu.runState->TimeBase & 0xFFFFFFFF) | ((ulong)value << 32);
                    break;
                case 921: // WPAR: resets the write-gather pipe (partial burst discarded).
                    cpu.SPr[921] = value & ~1u;
                    HWController.CP.GatherCount = 0;
                    break;
                case 923: // DMAL trigger: locked-cache/external-memory transfer.
                    cpu.SPr[923] = value;
                    return cpu.ExecuteLockedCacheDMA();
                case SDR1:
                    if (cpu.SPr[op.SPR] != value)
                    {
                        cpu.SPr[op.SPR] = value;
                        cpu.tlb.InvalidateDataTranslations();
                        cpu.tlb.InvalidateInstructionTranslations();
                        cpu.runState->MappingValid = false;
                    }
                    break;
                case >= 528 and <= 535: // Instruction BAT register pairs.
                    if (cpu.SPr[op.SPR] != value)
                    {
                        cpu.SPr[op.SPR] = value;
                        cpu.tlb.InvalidateInstructionTranslations();
                        cpu.runState->MappingValid = false;
                    }
                    break;
                case >= 536 and <= 543: // Data BAT register pairs.
                    if (cpu.SPr[op.SPR] != value)
                    {
                        cpu.SPr[op.SPR] = value;
                        cpu.tlb.InvalidateDataTranslations();
                    }
                    break;
                case 268:
                case 269:
                case 287: // Read-only time base/PVR encodings.
                    cpu.runState->ExceptionCause = 0x00080000;
                    return EXC_Program;
                default:
                    cpu.SPr[op.SPR] = value;
                    break;
            }
            return 0;
        }

        public static int _ASM_MTSR(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x4000) != 0)
            {
                cpu.runState->ExceptionCause = 0x00040000;
                return EXC_Program;
            }
            int segment = op.Ra & 15;
            uint value = cpu.GPr[op.Rd].u32;
            if (cpu.SR[segment] != value)
            {
                cpu.SR[segment] = value;
                cpu.tlb.InvalidateDataTranslations();
                cpu.tlb.InvalidateInstructionTranslations();
                cpu.runState->MappingValid = false;
            }
            return 0;
        }

        public static int _ASM_MTSRIN(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x4000) != 0)
            {
                cpu.runState->ExceptionCause = 0x00040000;
                return EXC_Program;
            }
            uint segment = cpu.GPr[op.Rb].u32 >> 28;
            uint value = cpu.GPr[op.Rd].u32;
            if (cpu.SR[segment] != value)
            {
                cpu.SR[segment] = value;
                cpu.tlb.InvalidateDataTranslations();
                cpu.tlb.InvalidateInstructionTranslations();
                cpu.runState->MappingValid = false;
            }
            return 0;
        }

        public static int _ASM_SC(Gekko cpu, ref ICacheEntry op)
        {
            return EXC_SystemCall;
        }

        public static int _ASM_SYNC(Gekko cpu, ref ICacheEntry op)
        {
            // Execution is synchronous; no guest cache contents are maintained.
            return 0;
        }

        public static int _ASM_TLBIE(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x4000) != 0)
            {
                cpu.runState->ExceptionCause = 0x00040000;
                return EXC_Program;
            }
            uint page = cpu.GPr[op.Rb].u32 >> 12;
            cpu.tlb.InvalidateTranslationPage(page);
            if ((((cpu.runState->BaseAddress + (cpu.runState->GlobalIndex << 2)) >> 12) & (Memory.TLB.TlbSets - 1)) ==
                (page & (Memory.TLB.TlbSets - 1)))
                cpu.runState->MappingValid = false;
            return 0;
        }

        public static int _ASM_TLBSYNC(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x4000) != 0)
            {
                cpu.runState->ExceptionCause = 0x00040000;
                return EXC_Program;
            }
            // Mapping invalidation completes synchronously in this interpreter.
            return 0;
        }

        public static int _ASM_TW(Gekko cpu, ref ICacheEntry op)
        {
            int a = cpu.GPr[op.Ra].s32;
            int b = cpu.GPr[op.Rb].s32;
            if (((op.Rd & 16) != 0 && a < b) ||
                ((op.Rd & 8) != 0 && a > b) ||
                ((op.Rd & 4) != 0 && a == b) ||
                ((op.Rd & 2) != 0 && (uint)a < (uint)b) ||
                ((op.Rd & 1) != 0 && (uint)a > (uint)b))
            {
                cpu.runState->ExceptionCause = 0x00020000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_TWI(Gekko cpu, ref ICacheEntry op)
        {
            int a = cpu.GPr[op.Ra].s32;
            int b = op.Displacement;
            if (((op.Rd & 16) != 0 && a < b) ||
                ((op.Rd & 8) != 0 && a > b) ||
                ((op.Rd & 4) != 0 && a == b) ||
                ((op.Rd & 2) != 0 && (uint)a < (uint)b) ||
                ((op.Rd & 1) != 0 && (uint)a > (uint)b))
            {
                cpu.runState->ExceptionCause = 0x00020000;
                return EXC_Program;
            }
            return 0;
        }

        //=================================================================== Cache control instructions
        public static int _ASM_DCBF(Gekko cpu, ref ICacheEntry op)
        {
            // As with EE CACHE, stores already reach their backing. No data-cache
            // transaction or address translation is needed by this memory model.
            return 0;
        }

        public static int _ASM_DCBI(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x4000) != 0)
            {
                cpu.runState->ExceptionCause = 0x00040000;
                return EXC_Program;
            }
            // Stores already reach the backing directly; there is no guest data cache.
            return 0;
        }

        public static int _ASM_DCBST(Gekko cpu, ref ICacheEntry op)
        {
            // Stores already reach the backing directly; there is no guest data cache.
            return 0;
        }

        public static int _ASM_DCBT(Gekko cpu, ref ICacheEntry op)
        {
            // Execution is synchronous; no guest cache contents are maintained.
            return 0;
        }

        public static int _ASM_DCBTST(Gekko cpu, ref ICacheEntry op)
        {
            // Execution is synchronous; no guest cache contents are maintained.
            return 0;
        }

        public static int _ASM_DCBZ(Gekko cpu, ref ICacheEntry op)
        {
            uint address = ((op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32) & ~31u;
            return cpu.tlb.TLB_Write_BlockZero(cpu, address);
        }

        public static int _ASM_DCBZ_L(Gekko cpu, ref ICacheEntry op)
        {
            if ((cpu.SPr[920] & 0x10000000) == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            uint address = ((op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32) & ~31u;
            return cpu.tlb.TLB_Write_BlockZero(cpu, address);
        }

        public static int _ASM_ICBI(Gekko cpu, ref ICacheEntry op)
        {
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32;
            // Decode entries are validated against the raw instruction on every fetch.
            // Keep the guest address translation and its exception behavior.
            return cpu.tlb.Translate(address, false, false, out _, out _);
        }

        //=================================================================== Floating-point and paired-single instructions
        //=================================================================== Scalar floating point
        public static int _ASM_FABS(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            cpu.FPr[op.Rd].u64 = cpu.FPr[op.Rb].u64 & 0x7FFFFFFFFFFFFFFF;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            return 0;
        }

        public static int _ASM_FADD(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            double a = cpu.FPr[op.Ra].ps0;
            double b = cpu.FPr[op.Rb].ps0;
            double c = 0;
            // NI mode treats denormalized arithmetic operands as signed zero.
            if ((*cpu.FPSCR & 4) != 0)
            {
                if (Math.Abs(a) < 2.2250738585072014E-308) a = Math.CopySign(0, a);
                if (Math.Abs(b) < 2.2250738585072014E-308) b = Math.CopySign(0, b);
                if (Math.Abs(c) < 2.2250738585072014E-308) c = Math.CopySign(0, c);
            }
            uint raised = 0;
            ulong aBits = BitConverter.DoubleToUInt64Bits(a);
            ulong bBits = BitConverter.DoubleToUInt64Bits(b);
            ulong cBits = BitConverter.DoubleToUInt64Bits(c);
            if ((double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(c) && (cBits & 0x0008000000000000) == 0))
                raised |= 0x01000000;
            if (double.IsInfinity(a) && double.IsInfinity(b) && Math.Sign(a) != Math.Sign(b))
                raised |= 0x00800000;
            double result = a + b;
            double residual = 0;
            if (double.IsFinite(result) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c))
            {
                double operand = b;
                double virtualOperand = result - a;
                residual = (a - (result - virtualOperand)) + (operand - virtualOperand);
            }
            if (double.IsNaN(result))
            {
                ulong payload = double.IsNaN(a) ? aBits : double.IsNaN(b) ? bBits : double.IsNaN(c) ? cBits : 0x7FF8000000000000;
                result = BitConverter.UInt64BitsToDouble(payload | 0x0008000000000000);
            }
            int rounding = (int)(*cpu.FPSCR & 3);
            double nearest = result;
            if (residual != 0 && double.IsFinite(result))
            {
                if ((rounding == 1 && ((result > 0 && residual < 0) || (result < 0 && residual > 0))) ||
                    (rounding == 2 && residual > 0) || (rounding == 3 && residual < 0))
                    result = residual > 0 ? double.BitIncrement(result) : double.BitDecrement(result);
            }
            bool inexact = residual != 0;
            const double minimumNormal = 2.2250738585072014E-308;
            if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < minimumNormal)
            {
                result = Math.CopySign(0, result);
                inexact = true;
            }
            *cpu.FPSCR &= ~0x00060000u;
            if (inexact)
            {
                raised |= 0x02000000;
                *cpu.FPSCR |= 0x00020000;
                if (Math.Abs(result) > Math.Abs(nearest) || (result == nearest && ((result > 0 && residual < 0) || (result < 0 && residual > 0))))
                    *cpu.FPSCR |= 0x00040000;
                if (Math.Abs(result) < minimumNormal)
                    raised |= 0x08000000;
            }
            if (double.IsInfinity(result) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && (raised & 0x04000000) == 0)
            {
                raised |= 0x12000000;
                *cpu.FPSCR |= 0x00020000;
                if (rounding == 1 || (rounding == 2 && result < 0) || (rounding == 3 && result > 0))
                    result = Math.CopySign(double.MaxValue, result);
            }
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            bool suppress = ((raised & 0x01F80700) != 0 && (*cpu.FPSCR & 0x80) != 0) || ((raised & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0);
            if (!suppress)
            {
                cpu.FPr[op.Rd].ps0 = result;
                ulong resultBits = BitConverter.DoubleToUInt64Bits(result);
                uint classification = double.IsNaN(result) ? 17u : result == 0 ? ((resultBits >> 63) != 0 ? 18u : 2u) :
                    double.IsInfinity(result) ? (result < 0 ? 9u : 5u) :
                    Math.Abs(result) < minimumNormal ? (result < 0 ? 24u : 20u) : (result < 0 ? 8u : 4u);
                *cpu.FPSCR = (*cpu.FPSCR & ~0x0001F000u) | (classification << 12);
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_FADDS(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            double a = cpu.FPr[op.Ra].ps0;
            double b = cpu.FPr[op.Rb].ps0;
            double c = 0;
            // NI mode treats denormalized arithmetic operands as signed zero.
            if ((*cpu.FPSCR & 4) != 0)
            {
                if (Math.Abs(a) < 1.1754943508222875E-38) a = Math.CopySign(0, a);
                if (Math.Abs(b) < 1.1754943508222875E-38) b = Math.CopySign(0, b);
                if (Math.Abs(c) < 1.1754943508222875E-38) c = Math.CopySign(0, c);
            }
            uint raised = 0;
            ulong aBits = BitConverter.DoubleToUInt64Bits(a);
            ulong bBits = BitConverter.DoubleToUInt64Bits(b);
            ulong cBits = BitConverter.DoubleToUInt64Bits(c);
            if ((double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(c) && (cBits & 0x0008000000000000) == 0))
                raised |= 0x01000000;
            if (double.IsInfinity(a) && double.IsInfinity(b) && Math.Sign(a) != Math.Sign(b))
                raised |= 0x00800000;
            double result = a + b;
            double residual = 0;
            if (double.IsFinite(result) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c))
            {
                double operand = b;
                double virtualOperand = result - a;
                residual = (a - (result - virtualOperand)) + (operand - virtualOperand);
            }
            if (double.IsNaN(result))
            {
                ulong payload = double.IsNaN(a) ? aBits : double.IsNaN(b) ? bBits : double.IsNaN(c) ? cBits : 0x7FF8000000000000;
                result = BitConverter.UInt64BitsToDouble(payload | 0x0008000000000000);
            }
            int rounding = (int)(*cpu.FPSCR & 3);
            double nearest = result;
            bool overflow = double.IsInfinity((float)nearest) && double.IsFinite(nearest);
            result = (float)nearest;
            if (double.IsFinite(nearest) && result != nearest)
            {
                if ((rounding == 1 && Math.Abs(result) > Math.Abs(nearest)) || (rounding == 2 && result < nearest) || (rounding == 3 && result > nearest))
                    result = result > nearest ? float.BitDecrement((float)result) : float.BitIncrement((float)result);
            }
            bool inexact = !double.IsNaN(result) && (result != nearest || residual != 0);
            const double minimumNormal = 1.1754943508222875E-38;
            if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < minimumNormal)
            {
                result = Math.CopySign(0, result);
                inexact = true;
            }
            *cpu.FPSCR &= ~0x00060000u;
            if (inexact)
            {
                raised |= 0x02000000;
                *cpu.FPSCR |= 0x00020000;
                if (Math.Abs(result) > Math.Abs(nearest) || (result == nearest && ((result > 0 && residual < 0) || (result < 0 && residual > 0))))
                    *cpu.FPSCR |= 0x00040000;
                if (Math.Abs(result) < minimumNormal)
                    raised |= 0x08000000;
            }
            if ((overflow || double.IsInfinity(result)) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && (raised & 0x04000000) == 0)
            {
                raised |= 0x12000000;
                *cpu.FPSCR |= 0x00020000;
                if (rounding == 1 || (rounding == 2 && result < 0) || (rounding == 3 && result > 0))
                    result = Math.CopySign(float.MaxValue, result);
            }
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            bool suppress = ((raised & 0x01F80700) != 0 && (*cpu.FPSCR & 0x80) != 0) || ((raised & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0);
            if (!suppress)
            {
                cpu.FPr[op.Rd].ps0 = result;
                if ((cpu.SPr[920] & 0x20000000) != 0)
                    cpu.FPr[op.Rd].ps1 = result;
                ulong resultBits = BitConverter.DoubleToUInt64Bits(result);
                uint classification = double.IsNaN(result) ? 17u : result == 0 ? ((resultBits >> 63) != 0 ? 18u : 2u) :
                    double.IsInfinity(result) ? (result < 0 ? 9u : 5u) :
                    Math.Abs(result) < minimumNormal ? (result < 0 ? 24u : 20u) : (result < 0 ? 8u : 4u);
                *cpu.FPSCR = (*cpu.FPSCR & ~0x0001F000u) | (classification << 12);
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_FCMPO(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            double a = cpu.FPr[op.Ra].ps0;
            double b = cpu.FPr[op.Rb].ps0;
            ulong aBits = cpu.FPr[op.Ra].u64;
            ulong bBits = cpu.FPr[op.Rb].u64;
            bool unordered = double.IsNaN(a) || double.IsNaN(b);
            bool signaling = (double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) || (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0);
            uint raised = signaling ? 0x01000000u : 0;
            if (unordered && (!signaling || (*cpu.FPSCR & 0x80) == 0))
                raised |= 0x00080000;
            uint field = unordered ? 1u : a < b ? 8u : a > b ? 4u : 2u;
            int shift = 28 - (op.Rd >> 2) * 4;
            *cpu.CR = (*cpu.CR & ~(15u << shift)) | (field << shift);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x0000F000u) | (field << 12);
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_FCMPU(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            double a = cpu.FPr[op.Ra].ps0;
            double b = cpu.FPr[op.Rb].ps0;
            ulong aBits = cpu.FPr[op.Ra].u64;
            ulong bBits = cpu.FPr[op.Rb].u64;
            bool unordered = double.IsNaN(a) || double.IsNaN(b);
            bool signaling = (double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) || (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0);
            uint raised = signaling ? 0x01000000u : 0;
            uint field = unordered ? 1u : a < b ? 8u : a > b ? 4u : 2u;
            int shift = 28 - (op.Rd >> 2) * 4;
            *cpu.CR = (*cpu.CR & ~(15u << shift)) | (field << shift);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x0000F000u) | (field << 12);
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_FCTIW(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            double source = cpu.FPr[op.Rb].ps0;
            double rounded = (*cpu.FPSCR & 3) switch
            {
                0 => Math.Round(source, MidpointRounding.ToEven),
                1 => Math.Truncate(source),
                2 => Math.Ceiling(source),
                _ => Math.Floor(source)
            };
            bool invalid = double.IsNaN(source) || rounded > int.MaxValue || rounded < int.MinValue;
            uint raised = invalid ? 0x00000100u : 0;
            if (double.IsNaN(source) && (cpu.FPr[op.Rb].u64 & 0x0008000000000000) == 0)
                raised |= 0x01000000;
            *cpu.FPSCR &= ~0x00060000u;
            if (!invalid && rounded != source)
            {
                raised |= 0x02000000;
                *cpu.FPSCR |= 0x00020000;
                if (Math.Abs(rounded) > Math.Abs(source))
                    *cpu.FPSCR |= 0x00040000;
            }
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            if (!invalid || (*cpu.FPSCR & 0x80) == 0)
            {
                int integer = double.IsNaN(source) || rounded < int.MinValue ? int.MinValue : rounded > int.MaxValue ? int.MaxValue : (int)rounded;
                cpu.FPr[op.Rd].u64 = 0xFFF8000000000000 | (uint)integer;
                if (integer == 0 && (cpu.FPr[op.Rb].u64 >> 63) != 0)
                    cpu.FPr[op.Rd].u64 |= 0x100000000;
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_FCTIWZ(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            double source = cpu.FPr[op.Rb].ps0;
            double rounded = Math.Truncate(source);
            bool invalid = double.IsNaN(source) || rounded > int.MaxValue || rounded < int.MinValue;
            uint raised = invalid ? 0x00000100u : 0;
            if (double.IsNaN(source) && (cpu.FPr[op.Rb].u64 & 0x0008000000000000) == 0)
                raised |= 0x01000000;
            *cpu.FPSCR &= ~0x00060000u;
            if (!invalid && rounded != source)
            {
                raised |= 0x02000000;
                *cpu.FPSCR |= 0x00020000;
                if (Math.Abs(rounded) > Math.Abs(source))
                    *cpu.FPSCR |= 0x00040000;
            }
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            if (!invalid || (*cpu.FPSCR & 0x80) == 0)
            {
                int integer = double.IsNaN(source) || rounded < int.MinValue ? int.MinValue : rounded > int.MaxValue ? int.MaxValue : (int)rounded;
                cpu.FPr[op.Rd].u64 = 0xFFF8000000000000 | (uint)integer;
                if (integer == 0 && (cpu.FPr[op.Rb].u64 >> 63) != 0)
                    cpu.FPr[op.Rd].u64 |= 0x100000000;
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_FDIV(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            double a = cpu.FPr[op.Ra].ps0;
            double b = cpu.FPr[op.Rb].ps0;
            double c = 0;
            // NI mode treats denormalized arithmetic operands as signed zero.
            if ((*cpu.FPSCR & 4) != 0)
            {
                if (Math.Abs(a) < 2.2250738585072014E-308) a = Math.CopySign(0, a);
                if (Math.Abs(b) < 2.2250738585072014E-308) b = Math.CopySign(0, b);
                if (Math.Abs(c) < 2.2250738585072014E-308) c = Math.CopySign(0, c);
            }
            uint raised = 0;
            ulong aBits = BitConverter.DoubleToUInt64Bits(a);
            ulong bBits = BitConverter.DoubleToUInt64Bits(b);
            ulong cBits = BitConverter.DoubleToUInt64Bits(c);
            if ((double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(c) && (cBits & 0x0008000000000000) == 0))
                raised |= 0x01000000;
            if (a == 0 && b == 0)
                raised |= 0x00200000;
            if (double.IsInfinity(a) && double.IsInfinity(b))
                raised |= 0x00400000;
            if (b == 0 && double.IsFinite(a) && a != 0)
                raised |= 0x04000000;
            double result = a / b;
            double residual = 0;
            if (double.IsFinite(result) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c))
            {
                residual = Math.FusedMultiplyAdd(-result, b, a) / b;
            }
            if (double.IsNaN(result))
            {
                ulong payload = double.IsNaN(a) ? aBits : double.IsNaN(b) ? bBits : double.IsNaN(c) ? cBits : 0x7FF8000000000000;
                result = BitConverter.UInt64BitsToDouble(payload | 0x0008000000000000);
            }
            int rounding = (int)(*cpu.FPSCR & 3);
            double nearest = result;
            if (residual != 0 && double.IsFinite(result))
            {
                if ((rounding == 1 && ((result > 0 && residual < 0) || (result < 0 && residual > 0))) ||
                    (rounding == 2 && residual > 0) || (rounding == 3 && residual < 0))
                    result = residual > 0 ? double.BitIncrement(result) : double.BitDecrement(result);
            }
            bool inexact = residual != 0;
            const double minimumNormal = 2.2250738585072014E-308;
            if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < minimumNormal)
            {
                result = Math.CopySign(0, result);
                inexact = true;
            }
            *cpu.FPSCR &= ~0x00060000u;
            if (inexact)
            {
                raised |= 0x02000000;
                *cpu.FPSCR |= 0x00020000;
                if (Math.Abs(result) > Math.Abs(nearest) || (result == nearest && ((result > 0 && residual < 0) || (result < 0 && residual > 0))))
                    *cpu.FPSCR |= 0x00040000;
                if (Math.Abs(result) < minimumNormal)
                    raised |= 0x08000000;
            }
            if (double.IsInfinity(result) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && (raised & 0x04000000) == 0)
            {
                raised |= 0x12000000;
                *cpu.FPSCR |= 0x00020000;
                if (rounding == 1 || (rounding == 2 && result < 0) || (rounding == 3 && result > 0))
                    result = Math.CopySign(double.MaxValue, result);
            }
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            bool suppress = ((raised & 0x01F80700) != 0 && (*cpu.FPSCR & 0x80) != 0) || ((raised & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0);
            if (!suppress)
            {
                cpu.FPr[op.Rd].ps0 = result;
                ulong resultBits = BitConverter.DoubleToUInt64Bits(result);
                uint classification = double.IsNaN(result) ? 17u : result == 0 ? ((resultBits >> 63) != 0 ? 18u : 2u) :
                    double.IsInfinity(result) ? (result < 0 ? 9u : 5u) :
                    Math.Abs(result) < minimumNormal ? (result < 0 ? 24u : 20u) : (result < 0 ? 8u : 4u);
                *cpu.FPSCR = (*cpu.FPSCR & ~0x0001F000u) | (classification << 12);
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_FDIVS(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            double a = cpu.FPr[op.Ra].ps0;
            double b = cpu.FPr[op.Rb].ps0;
            double c = 0;
            // NI mode treats denormalized arithmetic operands as signed zero.
            if ((*cpu.FPSCR & 4) != 0)
            {
                if (Math.Abs(a) < 1.1754943508222875E-38) a = Math.CopySign(0, a);
                if (Math.Abs(b) < 1.1754943508222875E-38) b = Math.CopySign(0, b);
                if (Math.Abs(c) < 1.1754943508222875E-38) c = Math.CopySign(0, c);
            }
            uint raised = 0;
            ulong aBits = BitConverter.DoubleToUInt64Bits(a);
            ulong bBits = BitConverter.DoubleToUInt64Bits(b);
            ulong cBits = BitConverter.DoubleToUInt64Bits(c);
            if ((double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(c) && (cBits & 0x0008000000000000) == 0))
                raised |= 0x01000000;
            if (a == 0 && b == 0)
                raised |= 0x00200000;
            if (double.IsInfinity(a) && double.IsInfinity(b))
                raised |= 0x00400000;
            if (b == 0 && double.IsFinite(a) && a != 0)
                raised |= 0x04000000;
            double result = a / b;
            double residual = 0;
            if (double.IsFinite(result) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c))
            {
                residual = Math.FusedMultiplyAdd(-result, b, a) / b;
            }
            if (double.IsNaN(result))
            {
                ulong payload = double.IsNaN(a) ? aBits : double.IsNaN(b) ? bBits : double.IsNaN(c) ? cBits : 0x7FF8000000000000;
                result = BitConverter.UInt64BitsToDouble(payload | 0x0008000000000000);
            }
            int rounding = (int)(*cpu.FPSCR & 3);
            double nearest = result;
            bool overflow = double.IsInfinity((float)nearest) && double.IsFinite(nearest);
            result = (float)nearest;
            if (double.IsFinite(nearest) && result != nearest)
            {
                if ((rounding == 1 && Math.Abs(result) > Math.Abs(nearest)) || (rounding == 2 && result < nearest) || (rounding == 3 && result > nearest))
                    result = result > nearest ? float.BitDecrement((float)result) : float.BitIncrement((float)result);
            }
            bool inexact = !double.IsNaN(result) && (result != nearest || residual != 0);
            const double minimumNormal = 1.1754943508222875E-38;
            if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < minimumNormal)
            {
                result = Math.CopySign(0, result);
                inexact = true;
            }
            *cpu.FPSCR &= ~0x00060000u;
            if (inexact)
            {
                raised |= 0x02000000;
                *cpu.FPSCR |= 0x00020000;
                if (Math.Abs(result) > Math.Abs(nearest) || (result == nearest && ((result > 0 && residual < 0) || (result < 0 && residual > 0))))
                    *cpu.FPSCR |= 0x00040000;
                if (Math.Abs(result) < minimumNormal)
                    raised |= 0x08000000;
            }
            if ((overflow || double.IsInfinity(result)) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && (raised & 0x04000000) == 0)
            {
                raised |= 0x12000000;
                *cpu.FPSCR |= 0x00020000;
                if (rounding == 1 || (rounding == 2 && result < 0) || (rounding == 3 && result > 0))
                    result = Math.CopySign(float.MaxValue, result);
            }
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            bool suppress = ((raised & 0x01F80700) != 0 && (*cpu.FPSCR & 0x80) != 0) || ((raised & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0);
            if (!suppress)
            {
                cpu.FPr[op.Rd].ps0 = result;
                if ((cpu.SPr[920] & 0x20000000) != 0)
                    cpu.FPr[op.Rd].ps1 = result;
                ulong resultBits = BitConverter.DoubleToUInt64Bits(result);
                uint classification = double.IsNaN(result) ? 17u : result == 0 ? ((resultBits >> 63) != 0 ? 18u : 2u) :
                    double.IsInfinity(result) ? (result < 0 ? 9u : 5u) :
                    Math.Abs(result) < minimumNormal ? (result < 0 ? 24u : 20u) : (result < 0 ? 8u : 4u);
                *cpu.FPSCR = (*cpu.FPSCR & ~0x0001F000u) | (classification << 12);
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_FMADD(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            double a = cpu.FPr[op.Ra].ps0;
            double b = cpu.FPr[op.Rb].ps0;
            double c = cpu.FPr[op.FC].ps0;
            // NI mode treats denormalized arithmetic operands as signed zero.
            if ((*cpu.FPSCR & 4) != 0)
            {
                if (Math.Abs(a) < 2.2250738585072014E-308) a = Math.CopySign(0, a);
                if (Math.Abs(b) < 2.2250738585072014E-308) b = Math.CopySign(0, b);
                if (Math.Abs(c) < 2.2250738585072014E-308) c = Math.CopySign(0, c);
            }
            uint raised = 0;
            ulong aBits = BitConverter.DoubleToUInt64Bits(a);
            ulong bBits = BitConverter.DoubleToUInt64Bits(b);
            ulong cBits = BitConverter.DoubleToUInt64Bits(c);
            if ((double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(c) && (cBits & 0x0008000000000000) == 0))
                raised |= 0x01000000;
            if ((a == 0 && double.IsInfinity(c)) || (c == 0 && double.IsInfinity(a)))
                raised |= 0x00100000;
            if ((double.IsInfinity(a) || double.IsInfinity(c)) && a != 0 && c != 0 && !double.IsNaN(a) && !double.IsNaN(c) && double.IsInfinity(b) && Math.Sign(a) * Math.Sign(c) != Math.Sign(b))
                raised |= 0x00800000;
            double result = Math.FusedMultiplyAdd(a, c, b);
            double residual = 0;
            if (double.IsFinite(result) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c))
            {
                double product = a * c;
                double productError = Math.FusedMultiplyAdd(a, c, -product);
                double operand = b;
                double sum = product + operand;
                double virtualOperand = sum - product;
                double sumError = (product - (sum - virtualOperand)) + (operand - virtualOperand);
                residual =  (sum - result + (productError + sumError));
            }
            if (double.IsNaN(result))
            {
                ulong payload = double.IsNaN(a) ? aBits : double.IsNaN(b) ? bBits : double.IsNaN(c) ? cBits : 0x7FF8000000000000;
                result = BitConverter.UInt64BitsToDouble(payload | 0x0008000000000000);
            }
            int rounding = (int)(*cpu.FPSCR & 3);
            double nearest = result;
            if (residual != 0 && double.IsFinite(result))
            {
                if ((rounding == 1 && ((result > 0 && residual < 0) || (result < 0 && residual > 0))) ||
                    (rounding == 2 && residual > 0) || (rounding == 3 && residual < 0))
                    result = residual > 0 ? double.BitIncrement(result) : double.BitDecrement(result);
            }
            bool inexact = residual != 0;
            const double minimumNormal = 2.2250738585072014E-308;
            if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < minimumNormal)
            {
                result = Math.CopySign(0, result);
                inexact = true;
            }
            *cpu.FPSCR &= ~0x00060000u;
            if (inexact)
            {
                raised |= 0x02000000;
                *cpu.FPSCR |= 0x00020000;
                if (Math.Abs(result) > Math.Abs(nearest) || (result == nearest && ((result > 0 && residual < 0) || (result < 0 && residual > 0))))
                    *cpu.FPSCR |= 0x00040000;
                if (Math.Abs(result) < minimumNormal)
                    raised |= 0x08000000;
            }
            if (double.IsInfinity(result) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && (raised & 0x04000000) == 0)
            {
                raised |= 0x12000000;
                *cpu.FPSCR |= 0x00020000;
                if (rounding == 1 || (rounding == 2 && result < 0) || (rounding == 3 && result > 0))
                    result = Math.CopySign(double.MaxValue, result);
            }
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            bool suppress = ((raised & 0x01F80700) != 0 && (*cpu.FPSCR & 0x80) != 0) || ((raised & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0);
            if (!suppress)
            {
                cpu.FPr[op.Rd].ps0 = result;
                ulong resultBits = BitConverter.DoubleToUInt64Bits(result);
                uint classification = double.IsNaN(result) ? 17u : result == 0 ? ((resultBits >> 63) != 0 ? 18u : 2u) :
                    double.IsInfinity(result) ? (result < 0 ? 9u : 5u) :
                    Math.Abs(result) < minimumNormal ? (result < 0 ? 24u : 20u) : (result < 0 ? 8u : 4u);
                *cpu.FPSCR = (*cpu.FPSCR & ~0x0001F000u) | (classification << 12);
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_FMADDS(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            double a = cpu.FPr[op.Ra].ps0;
            double b = cpu.FPr[op.Rb].ps0;
            double c = cpu.FPr[op.FC].ps0;
            // NI mode treats denormalized arithmetic operands as signed zero.
            if ((*cpu.FPSCR & 4) != 0)
            {
                if (Math.Abs(a) < 1.1754943508222875E-38) a = Math.CopySign(0, a);
                if (Math.Abs(b) < 1.1754943508222875E-38) b = Math.CopySign(0, b);
                if (Math.Abs(c) < 1.1754943508222875E-38) c = Math.CopySign(0, c);
            }
            uint raised = 0;
            ulong aBits = BitConverter.DoubleToUInt64Bits(a);
            ulong bBits = BitConverter.DoubleToUInt64Bits(b);
            ulong cBits = BitConverter.DoubleToUInt64Bits(c);
            if ((double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(c) && (cBits & 0x0008000000000000) == 0))
                raised |= 0x01000000;
            if ((a == 0 && double.IsInfinity(c)) || (c == 0 && double.IsInfinity(a)))
                raised |= 0x00100000;
            if ((double.IsInfinity(a) || double.IsInfinity(c)) && a != 0 && c != 0 && !double.IsNaN(a) && !double.IsNaN(c) && double.IsInfinity(b) && Math.Sign(a) * Math.Sign(c) != Math.Sign(b))
                raised |= 0x00800000;
            double result = Math.FusedMultiplyAdd(a, c, b);
            double residual = 0;
            if (double.IsFinite(result) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c))
            {
                double product = a * c;
                double productError = Math.FusedMultiplyAdd(a, c, -product);
                double operand = b;
                double sum = product + operand;
                double virtualOperand = sum - product;
                double sumError = (product - (sum - virtualOperand)) + (operand - virtualOperand);
                residual =  (sum - result + (productError + sumError));
            }
            if (double.IsNaN(result))
            {
                ulong payload = double.IsNaN(a) ? aBits : double.IsNaN(b) ? bBits : double.IsNaN(c) ? cBits : 0x7FF8000000000000;
                result = BitConverter.UInt64BitsToDouble(payload | 0x0008000000000000);
            }
            int rounding = (int)(*cpu.FPSCR & 3);
            double nearest = result;
            bool overflow = double.IsInfinity((float)nearest) && double.IsFinite(nearest);
            result = (float)nearest;
            if (double.IsFinite(nearest) && result != nearest)
            {
                if ((rounding == 1 && Math.Abs(result) > Math.Abs(nearest)) || (rounding == 2 && result < nearest) || (rounding == 3 && result > nearest))
                    result = result > nearest ? float.BitDecrement((float)result) : float.BitIncrement((float)result);
            }
            bool inexact = !double.IsNaN(result) && (result != nearest || residual != 0);
            const double minimumNormal = 1.1754943508222875E-38;
            if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < minimumNormal)
            {
                result = Math.CopySign(0, result);
                inexact = true;
            }
            *cpu.FPSCR &= ~0x00060000u;
            if (inexact)
            {
                raised |= 0x02000000;
                *cpu.FPSCR |= 0x00020000;
                if (Math.Abs(result) > Math.Abs(nearest) || (result == nearest && ((result > 0 && residual < 0) || (result < 0 && residual > 0))))
                    *cpu.FPSCR |= 0x00040000;
                if (Math.Abs(result) < minimumNormal)
                    raised |= 0x08000000;
            }
            if ((overflow || double.IsInfinity(result)) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && (raised & 0x04000000) == 0)
            {
                raised |= 0x12000000;
                *cpu.FPSCR |= 0x00020000;
                if (rounding == 1 || (rounding == 2 && result < 0) || (rounding == 3 && result > 0))
                    result = Math.CopySign(float.MaxValue, result);
            }
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            bool suppress = ((raised & 0x01F80700) != 0 && (*cpu.FPSCR & 0x80) != 0) || ((raised & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0);
            if (!suppress)
            {
                cpu.FPr[op.Rd].ps0 = result;
                if ((cpu.SPr[920] & 0x20000000) != 0)
                    cpu.FPr[op.Rd].ps1 = result;
                ulong resultBits = BitConverter.DoubleToUInt64Bits(result);
                uint classification = double.IsNaN(result) ? 17u : result == 0 ? ((resultBits >> 63) != 0 ? 18u : 2u) :
                    double.IsInfinity(result) ? (result < 0 ? 9u : 5u) :
                    Math.Abs(result) < minimumNormal ? (result < 0 ? 24u : 20u) : (result < 0 ? 8u : 4u);
                *cpu.FPSCR = (*cpu.FPSCR & ~0x0001F000u) | (classification << 12);
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_FMR(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            cpu.FPr[op.Rd].u64 = cpu.FPr[op.Rb].u64;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            return 0;
        }

        public static int _ASM_FMSUB(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            double a = cpu.FPr[op.Ra].ps0;
            double b = cpu.FPr[op.Rb].ps0;
            double c = cpu.FPr[op.FC].ps0;
            // NI mode treats denormalized arithmetic operands as signed zero.
            if ((*cpu.FPSCR & 4) != 0)
            {
                if (Math.Abs(a) < 2.2250738585072014E-308) a = Math.CopySign(0, a);
                if (Math.Abs(b) < 2.2250738585072014E-308) b = Math.CopySign(0, b);
                if (Math.Abs(c) < 2.2250738585072014E-308) c = Math.CopySign(0, c);
            }
            uint raised = 0;
            ulong aBits = BitConverter.DoubleToUInt64Bits(a);
            ulong bBits = BitConverter.DoubleToUInt64Bits(b);
            ulong cBits = BitConverter.DoubleToUInt64Bits(c);
            if ((double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(c) && (cBits & 0x0008000000000000) == 0))
                raised |= 0x01000000;
            if ((a == 0 && double.IsInfinity(c)) || (c == 0 && double.IsInfinity(a)))
                raised |= 0x00100000;
            if ((double.IsInfinity(a) || double.IsInfinity(c)) && a != 0 && c != 0 && !double.IsNaN(a) && !double.IsNaN(c) && double.IsInfinity(b) && Math.Sign(a) * Math.Sign(c) == Math.Sign(b))
                raised |= 0x00800000;
            double result = Math.FusedMultiplyAdd(a, c, -b);
            double residual = 0;
            if (double.IsFinite(result) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c))
            {
                double product = a * c;
                double productError = Math.FusedMultiplyAdd(a, c, -product);
                double operand = -b;
                double sum = product + operand;
                double virtualOperand = sum - product;
                double sumError = (product - (sum - virtualOperand)) + (operand - virtualOperand);
                residual =  (sum - result + (productError + sumError));
            }
            if (double.IsNaN(result))
            {
                ulong payload = double.IsNaN(a) ? aBits : double.IsNaN(b) ? bBits : double.IsNaN(c) ? cBits : 0x7FF8000000000000;
                result = BitConverter.UInt64BitsToDouble(payload | 0x0008000000000000);
            }
            int rounding = (int)(*cpu.FPSCR & 3);
            double nearest = result;
            if (residual != 0 && double.IsFinite(result))
            {
                if ((rounding == 1 && ((result > 0 && residual < 0) || (result < 0 && residual > 0))) ||
                    (rounding == 2 && residual > 0) || (rounding == 3 && residual < 0))
                    result = residual > 0 ? double.BitIncrement(result) : double.BitDecrement(result);
            }
            bool inexact = residual != 0;
            const double minimumNormal = 2.2250738585072014E-308;
            if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < minimumNormal)
            {
                result = Math.CopySign(0, result);
                inexact = true;
            }
            *cpu.FPSCR &= ~0x00060000u;
            if (inexact)
            {
                raised |= 0x02000000;
                *cpu.FPSCR |= 0x00020000;
                if (Math.Abs(result) > Math.Abs(nearest) || (result == nearest && ((result > 0 && residual < 0) || (result < 0 && residual > 0))))
                    *cpu.FPSCR |= 0x00040000;
                if (Math.Abs(result) < minimumNormal)
                    raised |= 0x08000000;
            }
            if (double.IsInfinity(result) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && (raised & 0x04000000) == 0)
            {
                raised |= 0x12000000;
                *cpu.FPSCR |= 0x00020000;
                if (rounding == 1 || (rounding == 2 && result < 0) || (rounding == 3 && result > 0))
                    result = Math.CopySign(double.MaxValue, result);
            }
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            bool suppress = ((raised & 0x01F80700) != 0 && (*cpu.FPSCR & 0x80) != 0) || ((raised & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0);
            if (!suppress)
            {
                cpu.FPr[op.Rd].ps0 = result;
                ulong resultBits = BitConverter.DoubleToUInt64Bits(result);
                uint classification = double.IsNaN(result) ? 17u : result == 0 ? ((resultBits >> 63) != 0 ? 18u : 2u) :
                    double.IsInfinity(result) ? (result < 0 ? 9u : 5u) :
                    Math.Abs(result) < minimumNormal ? (result < 0 ? 24u : 20u) : (result < 0 ? 8u : 4u);
                *cpu.FPSCR = (*cpu.FPSCR & ~0x0001F000u) | (classification << 12);
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_FMSUBS(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            double a = cpu.FPr[op.Ra].ps0;
            double b = cpu.FPr[op.Rb].ps0;
            double c = cpu.FPr[op.FC].ps0;
            // NI mode treats denormalized arithmetic operands as signed zero.
            if ((*cpu.FPSCR & 4) != 0)
            {
                if (Math.Abs(a) < 1.1754943508222875E-38) a = Math.CopySign(0, a);
                if (Math.Abs(b) < 1.1754943508222875E-38) b = Math.CopySign(0, b);
                if (Math.Abs(c) < 1.1754943508222875E-38) c = Math.CopySign(0, c);
            }
            uint raised = 0;
            ulong aBits = BitConverter.DoubleToUInt64Bits(a);
            ulong bBits = BitConverter.DoubleToUInt64Bits(b);
            ulong cBits = BitConverter.DoubleToUInt64Bits(c);
            if ((double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(c) && (cBits & 0x0008000000000000) == 0))
                raised |= 0x01000000;
            if ((a == 0 && double.IsInfinity(c)) || (c == 0 && double.IsInfinity(a)))
                raised |= 0x00100000;
            if ((double.IsInfinity(a) || double.IsInfinity(c)) && a != 0 && c != 0 && !double.IsNaN(a) && !double.IsNaN(c) && double.IsInfinity(b) && Math.Sign(a) * Math.Sign(c) == Math.Sign(b))
                raised |= 0x00800000;
            double result = Math.FusedMultiplyAdd(a, c, -b);
            double residual = 0;
            if (double.IsFinite(result) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c))
            {
                double product = a * c;
                double productError = Math.FusedMultiplyAdd(a, c, -product);
                double operand = -b;
                double sum = product + operand;
                double virtualOperand = sum - product;
                double sumError = (product - (sum - virtualOperand)) + (operand - virtualOperand);
                residual =  (sum - result + (productError + sumError));
            }
            if (double.IsNaN(result))
            {
                ulong payload = double.IsNaN(a) ? aBits : double.IsNaN(b) ? bBits : double.IsNaN(c) ? cBits : 0x7FF8000000000000;
                result = BitConverter.UInt64BitsToDouble(payload | 0x0008000000000000);
            }
            int rounding = (int)(*cpu.FPSCR & 3);
            double nearest = result;
            bool overflow = double.IsInfinity((float)nearest) && double.IsFinite(nearest);
            result = (float)nearest;
            if (double.IsFinite(nearest) && result != nearest)
            {
                if ((rounding == 1 && Math.Abs(result) > Math.Abs(nearest)) || (rounding == 2 && result < nearest) || (rounding == 3 && result > nearest))
                    result = result > nearest ? float.BitDecrement((float)result) : float.BitIncrement((float)result);
            }
            bool inexact = !double.IsNaN(result) && (result != nearest || residual != 0);
            const double minimumNormal = 1.1754943508222875E-38;
            if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < minimumNormal)
            {
                result = Math.CopySign(0, result);
                inexact = true;
            }
            *cpu.FPSCR &= ~0x00060000u;
            if (inexact)
            {
                raised |= 0x02000000;
                *cpu.FPSCR |= 0x00020000;
                if (Math.Abs(result) > Math.Abs(nearest) || (result == nearest && ((result > 0 && residual < 0) || (result < 0 && residual > 0))))
                    *cpu.FPSCR |= 0x00040000;
                if (Math.Abs(result) < minimumNormal)
                    raised |= 0x08000000;
            }
            if ((overflow || double.IsInfinity(result)) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && (raised & 0x04000000) == 0)
            {
                raised |= 0x12000000;
                *cpu.FPSCR |= 0x00020000;
                if (rounding == 1 || (rounding == 2 && result < 0) || (rounding == 3 && result > 0))
                    result = Math.CopySign(float.MaxValue, result);
            }
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            bool suppress = ((raised & 0x01F80700) != 0 && (*cpu.FPSCR & 0x80) != 0) || ((raised & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0);
            if (!suppress)
            {
                cpu.FPr[op.Rd].ps0 = result;
                if ((cpu.SPr[920] & 0x20000000) != 0)
                    cpu.FPr[op.Rd].ps1 = result;
                ulong resultBits = BitConverter.DoubleToUInt64Bits(result);
                uint classification = double.IsNaN(result) ? 17u : result == 0 ? ((resultBits >> 63) != 0 ? 18u : 2u) :
                    double.IsInfinity(result) ? (result < 0 ? 9u : 5u) :
                    Math.Abs(result) < minimumNormal ? (result < 0 ? 24u : 20u) : (result < 0 ? 8u : 4u);
                *cpu.FPSCR = (*cpu.FPSCR & ~0x0001F000u) | (classification << 12);
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_FMUL(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            double a = cpu.FPr[op.Ra].ps0;
            double b = 0;
            double c = cpu.FPr[op.FC].ps0;
            // NI mode treats denormalized arithmetic operands as signed zero.
            if ((*cpu.FPSCR & 4) != 0)
            {
                if (Math.Abs(a) < 2.2250738585072014E-308) a = Math.CopySign(0, a);
                if (Math.Abs(b) < 2.2250738585072014E-308) b = Math.CopySign(0, b);
                if (Math.Abs(c) < 2.2250738585072014E-308) c = Math.CopySign(0, c);
            }
            uint raised = 0;
            ulong aBits = BitConverter.DoubleToUInt64Bits(a);
            ulong bBits = BitConverter.DoubleToUInt64Bits(b);
            ulong cBits = BitConverter.DoubleToUInt64Bits(c);
            if ((double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(c) && (cBits & 0x0008000000000000) == 0))
                raised |= 0x01000000;
            if ((a == 0 && double.IsInfinity(c)) || (c == 0 && double.IsInfinity(a)))
                raised |= 0x00100000;
            
            double result = a * c;
            double residual = 0;
            if (double.IsFinite(result) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c))
            {
                residual = Math.FusedMultiplyAdd(a, c, -result);
            }
            if (double.IsNaN(result))
            {
                ulong payload = double.IsNaN(a) ? aBits : double.IsNaN(b) ? bBits : double.IsNaN(c) ? cBits : 0x7FF8000000000000;
                result = BitConverter.UInt64BitsToDouble(payload | 0x0008000000000000);
            }
            int rounding = (int)(*cpu.FPSCR & 3);
            double nearest = result;
            if (residual != 0 && double.IsFinite(result))
            {
                if ((rounding == 1 && ((result > 0 && residual < 0) || (result < 0 && residual > 0))) ||
                    (rounding == 2 && residual > 0) || (rounding == 3 && residual < 0))
                    result = residual > 0 ? double.BitIncrement(result) : double.BitDecrement(result);
            }
            bool inexact = residual != 0;
            const double minimumNormal = 2.2250738585072014E-308;
            if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < minimumNormal)
            {
                result = Math.CopySign(0, result);
                inexact = true;
            }
            *cpu.FPSCR &= ~0x00060000u;
            if (inexact)
            {
                raised |= 0x02000000;
                *cpu.FPSCR |= 0x00020000;
                if (Math.Abs(result) > Math.Abs(nearest) || (result == nearest && ((result > 0 && residual < 0) || (result < 0 && residual > 0))))
                    *cpu.FPSCR |= 0x00040000;
                if (Math.Abs(result) < minimumNormal)
                    raised |= 0x08000000;
            }
            if (double.IsInfinity(result) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && (raised & 0x04000000) == 0)
            {
                raised |= 0x12000000;
                *cpu.FPSCR |= 0x00020000;
                if (rounding == 1 || (rounding == 2 && result < 0) || (rounding == 3 && result > 0))
                    result = Math.CopySign(double.MaxValue, result);
            }
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            bool suppress = ((raised & 0x01F80700) != 0 && (*cpu.FPSCR & 0x80) != 0) || ((raised & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0);
            if (!suppress)
            {
                cpu.FPr[op.Rd].ps0 = result;
                ulong resultBits = BitConverter.DoubleToUInt64Bits(result);
                uint classification = double.IsNaN(result) ? 17u : result == 0 ? ((resultBits >> 63) != 0 ? 18u : 2u) :
                    double.IsInfinity(result) ? (result < 0 ? 9u : 5u) :
                    Math.Abs(result) < minimumNormal ? (result < 0 ? 24u : 20u) : (result < 0 ? 8u : 4u);
                *cpu.FPSCR = (*cpu.FPSCR & ~0x0001F000u) | (classification << 12);
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_FMULS(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            double a = cpu.FPr[op.Ra].ps0;
            double b = 0;
            double c = cpu.FPr[op.FC].ps0;
            // NI mode treats denormalized arithmetic operands as signed zero.
            if ((*cpu.FPSCR & 4) != 0)
            {
                if (Math.Abs(a) < 1.1754943508222875E-38) a = Math.CopySign(0, a);
                if (Math.Abs(b) < 1.1754943508222875E-38) b = Math.CopySign(0, b);
                if (Math.Abs(c) < 1.1754943508222875E-38) c = Math.CopySign(0, c);
            }
            uint raised = 0;
            ulong aBits = BitConverter.DoubleToUInt64Bits(a);
            ulong bBits = BitConverter.DoubleToUInt64Bits(b);
            ulong cBits = BitConverter.DoubleToUInt64Bits(c);
            if ((double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(c) && (cBits & 0x0008000000000000) == 0))
                raised |= 0x01000000;
            if ((a == 0 && double.IsInfinity(c)) || (c == 0 && double.IsInfinity(a)))
                raised |= 0x00100000;
            
            double result = a * c;
            double residual = 0;
            if (double.IsFinite(result) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c))
            {
                residual = Math.FusedMultiplyAdd(a, c, -result);
            }
            if (double.IsNaN(result))
            {
                ulong payload = double.IsNaN(a) ? aBits : double.IsNaN(b) ? bBits : double.IsNaN(c) ? cBits : 0x7FF8000000000000;
                result = BitConverter.UInt64BitsToDouble(payload | 0x0008000000000000);
            }
            int rounding = (int)(*cpu.FPSCR & 3);
            double nearest = result;
            bool overflow = double.IsInfinity((float)nearest) && double.IsFinite(nearest);
            result = (float)nearest;
            if (double.IsFinite(nearest) && result != nearest)
            {
                if ((rounding == 1 && Math.Abs(result) > Math.Abs(nearest)) || (rounding == 2 && result < nearest) || (rounding == 3 && result > nearest))
                    result = result > nearest ? float.BitDecrement((float)result) : float.BitIncrement((float)result);
            }
            bool inexact = !double.IsNaN(result) && (result != nearest || residual != 0);
            const double minimumNormal = 1.1754943508222875E-38;
            if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < minimumNormal)
            {
                result = Math.CopySign(0, result);
                inexact = true;
            }
            *cpu.FPSCR &= ~0x00060000u;
            if (inexact)
            {
                raised |= 0x02000000;
                *cpu.FPSCR |= 0x00020000;
                if (Math.Abs(result) > Math.Abs(nearest) || (result == nearest && ((result > 0 && residual < 0) || (result < 0 && residual > 0))))
                    *cpu.FPSCR |= 0x00040000;
                if (Math.Abs(result) < minimumNormal)
                    raised |= 0x08000000;
            }
            if ((overflow || double.IsInfinity(result)) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && (raised & 0x04000000) == 0)
            {
                raised |= 0x12000000;
                *cpu.FPSCR |= 0x00020000;
                if (rounding == 1 || (rounding == 2 && result < 0) || (rounding == 3 && result > 0))
                    result = Math.CopySign(float.MaxValue, result);
            }
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            bool suppress = ((raised & 0x01F80700) != 0 && (*cpu.FPSCR & 0x80) != 0) || ((raised & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0);
            if (!suppress)
            {
                cpu.FPr[op.Rd].ps0 = result;
                if ((cpu.SPr[920] & 0x20000000) != 0)
                    cpu.FPr[op.Rd].ps1 = result;
                ulong resultBits = BitConverter.DoubleToUInt64Bits(result);
                uint classification = double.IsNaN(result) ? 17u : result == 0 ? ((resultBits >> 63) != 0 ? 18u : 2u) :
                    double.IsInfinity(result) ? (result < 0 ? 9u : 5u) :
                    Math.Abs(result) < minimumNormal ? (result < 0 ? 24u : 20u) : (result < 0 ? 8u : 4u);
                *cpu.FPSCR = (*cpu.FPSCR & ~0x0001F000u) | (classification << 12);
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_FNABS(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            cpu.FPr[op.Rd].u64 = cpu.FPr[op.Rb].u64 | 0x8000000000000000;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            return 0;
        }

        public static int _ASM_FNEG(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            cpu.FPr[op.Rd].u64 = cpu.FPr[op.Rb].u64 ^ 0x8000000000000000;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            return 0;
        }

        public static int _ASM_FNMADD(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            double a = cpu.FPr[op.Ra].ps0;
            double b = cpu.FPr[op.Rb].ps0;
            double c = cpu.FPr[op.FC].ps0;
            // NI mode treats denormalized arithmetic operands as signed zero.
            if ((*cpu.FPSCR & 4) != 0)
            {
                if (Math.Abs(a) < 2.2250738585072014E-308) a = Math.CopySign(0, a);
                if (Math.Abs(b) < 2.2250738585072014E-308) b = Math.CopySign(0, b);
                if (Math.Abs(c) < 2.2250738585072014E-308) c = Math.CopySign(0, c);
            }
            uint raised = 0;
            ulong aBits = BitConverter.DoubleToUInt64Bits(a);
            ulong bBits = BitConverter.DoubleToUInt64Bits(b);
            ulong cBits = BitConverter.DoubleToUInt64Bits(c);
            if ((double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(c) && (cBits & 0x0008000000000000) == 0))
                raised |= 0x01000000;
            if ((a == 0 && double.IsInfinity(c)) || (c == 0 && double.IsInfinity(a)))
                raised |= 0x00100000;
            if ((double.IsInfinity(a) || double.IsInfinity(c)) && a != 0 && c != 0 && !double.IsNaN(a) && !double.IsNaN(c) && double.IsInfinity(b) && Math.Sign(a) * Math.Sign(c) != Math.Sign(b))
                raised |= 0x00800000;
            double result = -Math.FusedMultiplyAdd(a, c, b);
            double residual = 0;
            if (double.IsFinite(result) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c))
            {
                double product = a * c;
                double productError = Math.FusedMultiplyAdd(a, c, -product);
                double operand = b;
                double sum = product + operand;
                double virtualOperand = sum - product;
                double sumError = (product - (sum - virtualOperand)) + (operand - virtualOperand);
                residual =  -(sum - (-result) + (productError + sumError));
            }
            if (double.IsNaN(result))
            {
                ulong payload = double.IsNaN(a) ? aBits : double.IsNaN(b) ? bBits : double.IsNaN(c) ? cBits : 0x7FF8000000000000;
                result = BitConverter.UInt64BitsToDouble(payload | 0x0008000000000000);
            }
            int rounding = (int)(*cpu.FPSCR & 3);
            double nearest = result;
            if (residual != 0 && double.IsFinite(result))
            {
                if ((rounding == 1 && ((result > 0 && residual < 0) || (result < 0 && residual > 0))) ||
                    (rounding == 2 && residual > 0) || (rounding == 3 && residual < 0))
                    result = residual > 0 ? double.BitIncrement(result) : double.BitDecrement(result);
            }
            bool inexact = residual != 0;
            const double minimumNormal = 2.2250738585072014E-308;
            if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < minimumNormal)
            {
                result = Math.CopySign(0, result);
                inexact = true;
            }
            *cpu.FPSCR &= ~0x00060000u;
            if (inexact)
            {
                raised |= 0x02000000;
                *cpu.FPSCR |= 0x00020000;
                if (Math.Abs(result) > Math.Abs(nearest) || (result == nearest && ((result > 0 && residual < 0) || (result < 0 && residual > 0))))
                    *cpu.FPSCR |= 0x00040000;
                if (Math.Abs(result) < minimumNormal)
                    raised |= 0x08000000;
            }
            if (double.IsInfinity(result) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && (raised & 0x04000000) == 0)
            {
                raised |= 0x12000000;
                *cpu.FPSCR |= 0x00020000;
                if (rounding == 1 || (rounding == 2 && result < 0) || (rounding == 3 && result > 0))
                    result = Math.CopySign(double.MaxValue, result);
            }
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            bool suppress = ((raised & 0x01F80700) != 0 && (*cpu.FPSCR & 0x80) != 0) || ((raised & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0);
            if (!suppress)
            {
                cpu.FPr[op.Rd].ps0 = result;
                ulong resultBits = BitConverter.DoubleToUInt64Bits(result);
                uint classification = double.IsNaN(result) ? 17u : result == 0 ? ((resultBits >> 63) != 0 ? 18u : 2u) :
                    double.IsInfinity(result) ? (result < 0 ? 9u : 5u) :
                    Math.Abs(result) < minimumNormal ? (result < 0 ? 24u : 20u) : (result < 0 ? 8u : 4u);
                *cpu.FPSCR = (*cpu.FPSCR & ~0x0001F000u) | (classification << 12);
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_FNMADDS(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            double a = cpu.FPr[op.Ra].ps0;
            double b = cpu.FPr[op.Rb].ps0;
            double c = cpu.FPr[op.FC].ps0;
            // NI mode treats denormalized arithmetic operands as signed zero.
            if ((*cpu.FPSCR & 4) != 0)
            {
                if (Math.Abs(a) < 1.1754943508222875E-38) a = Math.CopySign(0, a);
                if (Math.Abs(b) < 1.1754943508222875E-38) b = Math.CopySign(0, b);
                if (Math.Abs(c) < 1.1754943508222875E-38) c = Math.CopySign(0, c);
            }
            uint raised = 0;
            ulong aBits = BitConverter.DoubleToUInt64Bits(a);
            ulong bBits = BitConverter.DoubleToUInt64Bits(b);
            ulong cBits = BitConverter.DoubleToUInt64Bits(c);
            if ((double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(c) && (cBits & 0x0008000000000000) == 0))
                raised |= 0x01000000;
            if ((a == 0 && double.IsInfinity(c)) || (c == 0 && double.IsInfinity(a)))
                raised |= 0x00100000;
            if ((double.IsInfinity(a) || double.IsInfinity(c)) && a != 0 && c != 0 && !double.IsNaN(a) && !double.IsNaN(c) && double.IsInfinity(b) && Math.Sign(a) * Math.Sign(c) != Math.Sign(b))
                raised |= 0x00800000;
            double result = -Math.FusedMultiplyAdd(a, c, b);
            double residual = 0;
            if (double.IsFinite(result) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c))
            {
                double product = a * c;
                double productError = Math.FusedMultiplyAdd(a, c, -product);
                double operand = b;
                double sum = product + operand;
                double virtualOperand = sum - product;
                double sumError = (product - (sum - virtualOperand)) + (operand - virtualOperand);
                residual =  -(sum - (-result) + (productError + sumError));
            }
            if (double.IsNaN(result))
            {
                ulong payload = double.IsNaN(a) ? aBits : double.IsNaN(b) ? bBits : double.IsNaN(c) ? cBits : 0x7FF8000000000000;
                result = BitConverter.UInt64BitsToDouble(payload | 0x0008000000000000);
            }
            int rounding = (int)(*cpu.FPSCR & 3);
            double nearest = result;
            bool overflow = double.IsInfinity((float)nearest) && double.IsFinite(nearest);
            result = (float)nearest;
            if (double.IsFinite(nearest) && result != nearest)
            {
                if ((rounding == 1 && Math.Abs(result) > Math.Abs(nearest)) || (rounding == 2 && result < nearest) || (rounding == 3 && result > nearest))
                    result = result > nearest ? float.BitDecrement((float)result) : float.BitIncrement((float)result);
            }
            bool inexact = !double.IsNaN(result) && (result != nearest || residual != 0);
            const double minimumNormal = 1.1754943508222875E-38;
            if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < minimumNormal)
            {
                result = Math.CopySign(0, result);
                inexact = true;
            }
            *cpu.FPSCR &= ~0x00060000u;
            if (inexact)
            {
                raised |= 0x02000000;
                *cpu.FPSCR |= 0x00020000;
                if (Math.Abs(result) > Math.Abs(nearest) || (result == nearest && ((result > 0 && residual < 0) || (result < 0 && residual > 0))))
                    *cpu.FPSCR |= 0x00040000;
                if (Math.Abs(result) < minimumNormal)
                    raised |= 0x08000000;
            }
            if ((overflow || double.IsInfinity(result)) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && (raised & 0x04000000) == 0)
            {
                raised |= 0x12000000;
                *cpu.FPSCR |= 0x00020000;
                if (rounding == 1 || (rounding == 2 && result < 0) || (rounding == 3 && result > 0))
                    result = Math.CopySign(float.MaxValue, result);
            }
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            bool suppress = ((raised & 0x01F80700) != 0 && (*cpu.FPSCR & 0x80) != 0) || ((raised & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0);
            if (!suppress)
            {
                cpu.FPr[op.Rd].ps0 = result;
                if ((cpu.SPr[920] & 0x20000000) != 0)
                    cpu.FPr[op.Rd].ps1 = result;
                ulong resultBits = BitConverter.DoubleToUInt64Bits(result);
                uint classification = double.IsNaN(result) ? 17u : result == 0 ? ((resultBits >> 63) != 0 ? 18u : 2u) :
                    double.IsInfinity(result) ? (result < 0 ? 9u : 5u) :
                    Math.Abs(result) < minimumNormal ? (result < 0 ? 24u : 20u) : (result < 0 ? 8u : 4u);
                *cpu.FPSCR = (*cpu.FPSCR & ~0x0001F000u) | (classification << 12);
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_FNMSUB(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            double a = cpu.FPr[op.Ra].ps0;
            double b = cpu.FPr[op.Rb].ps0;
            double c = cpu.FPr[op.FC].ps0;
            // NI mode treats denormalized arithmetic operands as signed zero.
            if ((*cpu.FPSCR & 4) != 0)
            {
                if (Math.Abs(a) < 2.2250738585072014E-308) a = Math.CopySign(0, a);
                if (Math.Abs(b) < 2.2250738585072014E-308) b = Math.CopySign(0, b);
                if (Math.Abs(c) < 2.2250738585072014E-308) c = Math.CopySign(0, c);
            }
            uint raised = 0;
            ulong aBits = BitConverter.DoubleToUInt64Bits(a);
            ulong bBits = BitConverter.DoubleToUInt64Bits(b);
            ulong cBits = BitConverter.DoubleToUInt64Bits(c);
            if ((double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(c) && (cBits & 0x0008000000000000) == 0))
                raised |= 0x01000000;
            if ((a == 0 && double.IsInfinity(c)) || (c == 0 && double.IsInfinity(a)))
                raised |= 0x00100000;
            if ((double.IsInfinity(a) || double.IsInfinity(c)) && a != 0 && c != 0 && !double.IsNaN(a) && !double.IsNaN(c) && double.IsInfinity(b) && Math.Sign(a) * Math.Sign(c) == Math.Sign(b))
                raised |= 0x00800000;
            double result = -Math.FusedMultiplyAdd(a, c, -b);
            double residual = 0;
            if (double.IsFinite(result) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c))
            {
                double product = a * c;
                double productError = Math.FusedMultiplyAdd(a, c, -product);
                double operand = -b;
                double sum = product + operand;
                double virtualOperand = sum - product;
                double sumError = (product - (sum - virtualOperand)) + (operand - virtualOperand);
                residual =  -(sum - (-result) + (productError + sumError));
            }
            if (double.IsNaN(result))
            {
                ulong payload = double.IsNaN(a) ? aBits : double.IsNaN(b) ? bBits : double.IsNaN(c) ? cBits : 0x7FF8000000000000;
                result = BitConverter.UInt64BitsToDouble(payload | 0x0008000000000000);
            }
            int rounding = (int)(*cpu.FPSCR & 3);
            double nearest = result;
            if (residual != 0 && double.IsFinite(result))
            {
                if ((rounding == 1 && ((result > 0 && residual < 0) || (result < 0 && residual > 0))) ||
                    (rounding == 2 && residual > 0) || (rounding == 3 && residual < 0))
                    result = residual > 0 ? double.BitIncrement(result) : double.BitDecrement(result);
            }
            bool inexact = residual != 0;
            const double minimumNormal = 2.2250738585072014E-308;
            if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < minimumNormal)
            {
                result = Math.CopySign(0, result);
                inexact = true;
            }
            *cpu.FPSCR &= ~0x00060000u;
            if (inexact)
            {
                raised |= 0x02000000;
                *cpu.FPSCR |= 0x00020000;
                if (Math.Abs(result) > Math.Abs(nearest) || (result == nearest && ((result > 0 && residual < 0) || (result < 0 && residual > 0))))
                    *cpu.FPSCR |= 0x00040000;
                if (Math.Abs(result) < minimumNormal)
                    raised |= 0x08000000;
            }
            if (double.IsInfinity(result) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && (raised & 0x04000000) == 0)
            {
                raised |= 0x12000000;
                *cpu.FPSCR |= 0x00020000;
                if (rounding == 1 || (rounding == 2 && result < 0) || (rounding == 3 && result > 0))
                    result = Math.CopySign(double.MaxValue, result);
            }
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            bool suppress = ((raised & 0x01F80700) != 0 && (*cpu.FPSCR & 0x80) != 0) || ((raised & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0);
            if (!suppress)
            {
                cpu.FPr[op.Rd].ps0 = result;
                ulong resultBits = BitConverter.DoubleToUInt64Bits(result);
                uint classification = double.IsNaN(result) ? 17u : result == 0 ? ((resultBits >> 63) != 0 ? 18u : 2u) :
                    double.IsInfinity(result) ? (result < 0 ? 9u : 5u) :
                    Math.Abs(result) < minimumNormal ? (result < 0 ? 24u : 20u) : (result < 0 ? 8u : 4u);
                *cpu.FPSCR = (*cpu.FPSCR & ~0x0001F000u) | (classification << 12);
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_FNMSUBS(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            double a = cpu.FPr[op.Ra].ps0;
            double b = cpu.FPr[op.Rb].ps0;
            double c = cpu.FPr[op.FC].ps0;
            // NI mode treats denormalized arithmetic operands as signed zero.
            if ((*cpu.FPSCR & 4) != 0)
            {
                if (Math.Abs(a) < 1.1754943508222875E-38) a = Math.CopySign(0, a);
                if (Math.Abs(b) < 1.1754943508222875E-38) b = Math.CopySign(0, b);
                if (Math.Abs(c) < 1.1754943508222875E-38) c = Math.CopySign(0, c);
            }
            uint raised = 0;
            ulong aBits = BitConverter.DoubleToUInt64Bits(a);
            ulong bBits = BitConverter.DoubleToUInt64Bits(b);
            ulong cBits = BitConverter.DoubleToUInt64Bits(c);
            if ((double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(c) && (cBits & 0x0008000000000000) == 0))
                raised |= 0x01000000;
            if ((a == 0 && double.IsInfinity(c)) || (c == 0 && double.IsInfinity(a)))
                raised |= 0x00100000;
            if ((double.IsInfinity(a) || double.IsInfinity(c)) && a != 0 && c != 0 && !double.IsNaN(a) && !double.IsNaN(c) && double.IsInfinity(b) && Math.Sign(a) * Math.Sign(c) == Math.Sign(b))
                raised |= 0x00800000;
            double result = -Math.FusedMultiplyAdd(a, c, -b);
            double residual = 0;
            if (double.IsFinite(result) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c))
            {
                double product = a * c;
                double productError = Math.FusedMultiplyAdd(a, c, -product);
                double operand = -b;
                double sum = product + operand;
                double virtualOperand = sum - product;
                double sumError = (product - (sum - virtualOperand)) + (operand - virtualOperand);
                residual =  -(sum - (-result) + (productError + sumError));
            }
            if (double.IsNaN(result))
            {
                ulong payload = double.IsNaN(a) ? aBits : double.IsNaN(b) ? bBits : double.IsNaN(c) ? cBits : 0x7FF8000000000000;
                result = BitConverter.UInt64BitsToDouble(payload | 0x0008000000000000);
            }
            int rounding = (int)(*cpu.FPSCR & 3);
            double nearest = result;
            bool overflow = double.IsInfinity((float)nearest) && double.IsFinite(nearest);
            result = (float)nearest;
            if (double.IsFinite(nearest) && result != nearest)
            {
                if ((rounding == 1 && Math.Abs(result) > Math.Abs(nearest)) || (rounding == 2 && result < nearest) || (rounding == 3 && result > nearest))
                    result = result > nearest ? float.BitDecrement((float)result) : float.BitIncrement((float)result);
            }
            bool inexact = !double.IsNaN(result) && (result != nearest || residual != 0);
            const double minimumNormal = 1.1754943508222875E-38;
            if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < minimumNormal)
            {
                result = Math.CopySign(0, result);
                inexact = true;
            }
            *cpu.FPSCR &= ~0x00060000u;
            if (inexact)
            {
                raised |= 0x02000000;
                *cpu.FPSCR |= 0x00020000;
                if (Math.Abs(result) > Math.Abs(nearest) || (result == nearest && ((result > 0 && residual < 0) || (result < 0 && residual > 0))))
                    *cpu.FPSCR |= 0x00040000;
                if (Math.Abs(result) < minimumNormal)
                    raised |= 0x08000000;
            }
            if ((overflow || double.IsInfinity(result)) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && (raised & 0x04000000) == 0)
            {
                raised |= 0x12000000;
                *cpu.FPSCR |= 0x00020000;
                if (rounding == 1 || (rounding == 2 && result < 0) || (rounding == 3 && result > 0))
                    result = Math.CopySign(float.MaxValue, result);
            }
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            bool suppress = ((raised & 0x01F80700) != 0 && (*cpu.FPSCR & 0x80) != 0) || ((raised & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0);
            if (!suppress)
            {
                cpu.FPr[op.Rd].ps0 = result;
                if ((cpu.SPr[920] & 0x20000000) != 0)
                    cpu.FPr[op.Rd].ps1 = result;
                ulong resultBits = BitConverter.DoubleToUInt64Bits(result);
                uint classification = double.IsNaN(result) ? 17u : result == 0 ? ((resultBits >> 63) != 0 ? 18u : 2u) :
                    double.IsInfinity(result) ? (result < 0 ? 9u : 5u) :
                    Math.Abs(result) < minimumNormal ? (result < 0 ? 24u : 20u) : (result < 0 ? 8u : 4u);
                *cpu.FPSCR = (*cpu.FPSCR & ~0x0001F000u) | (classification << 12);
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_FRES(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            double a = 0;
            double b = cpu.FPr[op.Rb].ps0;
            double c = 0;
            // NI mode treats denormalized arithmetic operands as signed zero.
            if ((*cpu.FPSCR & 4) != 0)
            {
                if (Math.Abs(a) < 1.1754943508222875E-38) a = Math.CopySign(0, a);
                if (Math.Abs(b) < 1.1754943508222875E-38) b = Math.CopySign(0, b);
                if (Math.Abs(c) < 1.1754943508222875E-38) c = Math.CopySign(0, c);
            }
            uint raised = 0;
            ulong aBits = BitConverter.DoubleToUInt64Bits(a);
            ulong bBits = BitConverter.DoubleToUInt64Bits(b);
            ulong cBits = BitConverter.DoubleToUInt64Bits(c);
            if ((double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(c) && (cBits & 0x0008000000000000) == 0))
                raised |= 0x01000000;
            if (b == 0)
                raised |= 0x04000000;
            
            double result = 1.0 / b;
            double residual = 0;
            if (double.IsFinite(result) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c))
            {
                
            }
            if (double.IsNaN(result))
            {
                ulong payload = double.IsNaN(a) ? aBits : double.IsNaN(b) ? bBits : double.IsNaN(c) ? cBits : 0x7FF8000000000000;
                result = BitConverter.UInt64BitsToDouble(payload | 0x0008000000000000);
            }
            int rounding = (int)(*cpu.FPSCR & 3);
            double nearest = result;
            bool overflow = double.IsInfinity((float)nearest) && double.IsFinite(nearest);
            result = (float)nearest;
            if (double.IsFinite(nearest) && result != nearest)
            {
                if ((rounding == 1 && Math.Abs(result) > Math.Abs(nearest)) || (rounding == 2 && result < nearest) || (rounding == 3 && result > nearest))
                    result = result > nearest ? float.BitDecrement((float)result) : float.BitIncrement((float)result);
            }
            bool inexact = !double.IsNaN(result) && (result != nearest || residual != 0);
            const double minimumNormal = 1.1754943508222875E-38;
            if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < minimumNormal)
            {
                result = Math.CopySign(0, result);
                inexact = true;
            }
            *cpu.FPSCR &= ~0x00060000u;
            if (inexact)
            {
                raised |= 0x02000000;
                *cpu.FPSCR |= 0x00020000;
                if (Math.Abs(result) > Math.Abs(nearest) || (result == nearest && ((result > 0 && residual < 0) || (result < 0 && residual > 0))))
                    *cpu.FPSCR |= 0x00040000;
                if (Math.Abs(result) < minimumNormal)
                    raised |= 0x08000000;
            }
            if ((overflow || double.IsInfinity(result)) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && (raised & 0x04000000) == 0)
            {
                raised |= 0x12000000;
                *cpu.FPSCR |= 0x00020000;
                if (rounding == 1 || (rounding == 2 && result < 0) || (rounding == 3 && result > 0))
                    result = Math.CopySign(float.MaxValue, result);
            }
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            bool suppress = ((raised & 0x01F80700) != 0 && (*cpu.FPSCR & 0x80) != 0) || ((raised & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0);
            if (!suppress)
            {
                cpu.FPr[op.Rd].ps0 = result;
                if ((cpu.SPr[920] & 0x20000000) != 0)
                    cpu.FPr[op.Rd].ps1 = result;
                ulong resultBits = BitConverter.DoubleToUInt64Bits(result);
                uint classification = double.IsNaN(result) ? 17u : result == 0 ? ((resultBits >> 63) != 0 ? 18u : 2u) :
                    double.IsInfinity(result) ? (result < 0 ? 9u : 5u) :
                    Math.Abs(result) < minimumNormal ? (result < 0 ? 24u : 20u) : (result < 0 ? 8u : 4u);
                *cpu.FPSCR = (*cpu.FPSCR & ~0x0001F000u) | (classification << 12);
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_FRSP(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            double a = 0;
            double b = cpu.FPr[op.Rb].ps0;
            double c = 0;
            // NI mode treats denormalized arithmetic operands as signed zero.
            if ((*cpu.FPSCR & 4) != 0)
            {
                if (Math.Abs(a) < 2.2250738585072014E-308) a = Math.CopySign(0, a);
                if (Math.Abs(b) < 2.2250738585072014E-308) b = Math.CopySign(0, b);
                if (Math.Abs(c) < 2.2250738585072014E-308) c = Math.CopySign(0, c);
            }
            uint raised = 0;
            ulong aBits = BitConverter.DoubleToUInt64Bits(a);
            ulong bBits = BitConverter.DoubleToUInt64Bits(b);
            ulong cBits = BitConverter.DoubleToUInt64Bits(c);
            if ((double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(c) && (cBits & 0x0008000000000000) == 0))
                raised |= 0x01000000;
            
            double result = b;
            double residual = 0;
            if (double.IsFinite(result) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c))
            {
                
            }
            if (double.IsNaN(result))
            {
                ulong payload = double.IsNaN(a) ? aBits : double.IsNaN(b) ? bBits : double.IsNaN(c) ? cBits : 0x7FF8000000000000;
                result = BitConverter.UInt64BitsToDouble(payload | 0x0008000000000000);
            }
            int rounding = (int)(*cpu.FPSCR & 3);
            double nearest = result;
            bool overflow = double.IsInfinity((float)nearest) && double.IsFinite(nearest);
            result = (float)nearest;
            if (double.IsFinite(nearest) && result != nearest)
            {
                if ((rounding == 1 && Math.Abs(result) > Math.Abs(nearest)) || (rounding == 2 && result < nearest) || (rounding == 3 && result > nearest))
                    result = result > nearest ? float.BitDecrement((float)result) : float.BitIncrement((float)result);
            }
            bool inexact = !double.IsNaN(result) && (result != nearest || residual != 0);
            const double minimumNormal = 1.1754943508222875E-38;
            if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < minimumNormal)
            {
                result = Math.CopySign(0, result);
                inexact = true;
            }
            *cpu.FPSCR &= ~0x00060000u;
            if (inexact)
            {
                raised |= 0x02000000;
                *cpu.FPSCR |= 0x00020000;
                if (Math.Abs(result) > Math.Abs(nearest) || (result == nearest && ((result > 0 && residual < 0) || (result < 0 && residual > 0))))
                    *cpu.FPSCR |= 0x00040000;
                if (Math.Abs(result) < minimumNormal)
                    raised |= 0x08000000;
            }
            if ((overflow || double.IsInfinity(result)) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && (raised & 0x04000000) == 0)
            {
                raised |= 0x12000000;
                *cpu.FPSCR |= 0x00020000;
                if (rounding == 1 || (rounding == 2 && result < 0) || (rounding == 3 && result > 0))
                    result = Math.CopySign(float.MaxValue, result);
            }
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            bool suppress = ((raised & 0x01F80700) != 0 && (*cpu.FPSCR & 0x80) != 0) || ((raised & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0);
            if (!suppress)
            {
                cpu.FPr[op.Rd].ps0 = result;
                if ((cpu.SPr[920] & 0x20000000) != 0)
                    cpu.FPr[op.Rd].ps1 = result;
                ulong resultBits = BitConverter.DoubleToUInt64Bits(result);
                uint classification = double.IsNaN(result) ? 17u : result == 0 ? ((resultBits >> 63) != 0 ? 18u : 2u) :
                    double.IsInfinity(result) ? (result < 0 ? 9u : 5u) :
                    Math.Abs(result) < minimumNormal ? (result < 0 ? 24u : 20u) : (result < 0 ? 8u : 4u);
                *cpu.FPSCR = (*cpu.FPSCR & ~0x0001F000u) | (classification << 12);
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_FRSQRTE(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            double a = 0;
            double b = cpu.FPr[op.Rb].ps0;
            double c = 0;
            // NI mode treats denormalized arithmetic operands as signed zero.
            if ((*cpu.FPSCR & 4) != 0)
            {
                if (Math.Abs(a) < 2.2250738585072014E-308) a = Math.CopySign(0, a);
                if (Math.Abs(b) < 2.2250738585072014E-308) b = Math.CopySign(0, b);
                if (Math.Abs(c) < 2.2250738585072014E-308) c = Math.CopySign(0, c);
            }
            uint raised = 0;
            ulong aBits = BitConverter.DoubleToUInt64Bits(a);
            ulong bBits = BitConverter.DoubleToUInt64Bits(b);
            ulong cBits = BitConverter.DoubleToUInt64Bits(c);
            if ((double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(c) && (cBits & 0x0008000000000000) == 0))
                raised |= 0x01000000;
            if (b == 0)
                raised |= 0x04000000;
            if (b < 0)
                raised |= 0x00000200;
            double result = 1.0 / Math.Sqrt(b);
            double residual = 0;
            if (double.IsFinite(result) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c))
            {
                
            }
            if (double.IsNaN(result))
            {
                ulong payload = double.IsNaN(a) ? aBits : double.IsNaN(b) ? bBits : double.IsNaN(c) ? cBits : 0x7FF8000000000000;
                result = BitConverter.UInt64BitsToDouble(payload | 0x0008000000000000);
            }
            int rounding = (int)(*cpu.FPSCR & 3);
            double nearest = result;
            if (residual != 0 && double.IsFinite(result))
            {
                if ((rounding == 1 && ((result > 0 && residual < 0) || (result < 0 && residual > 0))) ||
                    (rounding == 2 && residual > 0) || (rounding == 3 && residual < 0))
                    result = residual > 0 ? double.BitIncrement(result) : double.BitDecrement(result);
            }
            bool inexact = residual != 0;
            const double minimumNormal = 2.2250738585072014E-308;
            if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < minimumNormal)
            {
                result = Math.CopySign(0, result);
                inexact = true;
            }
            *cpu.FPSCR &= ~0x00060000u;
            if (inexact)
            {
                raised |= 0x02000000;
                *cpu.FPSCR |= 0x00020000;
                if (Math.Abs(result) > Math.Abs(nearest) || (result == nearest && ((result > 0 && residual < 0) || (result < 0 && residual > 0))))
                    *cpu.FPSCR |= 0x00040000;
                if (Math.Abs(result) < minimumNormal)
                    raised |= 0x08000000;
            }
            if (double.IsInfinity(result) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && (raised & 0x04000000) == 0)
            {
                raised |= 0x12000000;
                *cpu.FPSCR |= 0x00020000;
                if (rounding == 1 || (rounding == 2 && result < 0) || (rounding == 3 && result > 0))
                    result = Math.CopySign(double.MaxValue, result);
            }
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            bool suppress = ((raised & 0x01F80700) != 0 && (*cpu.FPSCR & 0x80) != 0) || ((raised & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0);
            if (!suppress)
            {
                cpu.FPr[op.Rd].ps0 = result;
                ulong resultBits = BitConverter.DoubleToUInt64Bits(result);
                uint classification = double.IsNaN(result) ? 17u : result == 0 ? ((resultBits >> 63) != 0 ? 18u : 2u) :
                    double.IsInfinity(result) ? (result < 0 ? 9u : 5u) :
                    Math.Abs(result) < minimumNormal ? (result < 0 ? 24u : 20u) : (result < 0 ? 8u : 4u);
                *cpu.FPSCR = (*cpu.FPSCR & ~0x0001F000u) | (classification << 12);
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_FSEL(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            ulong result = cpu.FPr[op.Ra].ps0 >= 0 ? cpu.FPr[op.FC].u64 : cpu.FPr[op.Rb].u64;
            cpu.FPr[op.Rd].u64 = result;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            return 0;
        }

        public static int _ASM_FSQRT(Gekko cpu, ref ICacheEntry op)
        {
            // Gekko does not implement the optional PowerPC square-root instructions.
            cpu.runState->ExceptionCause = 0x00080000;
            return EXC_Program;
        }

        public static int _ASM_FSQRTS(Gekko cpu, ref ICacheEntry op)
        {
            // Gekko does not implement the optional PowerPC square-root instructions.
            cpu.runState->ExceptionCause = 0x00080000;
            return EXC_Program;
        }

        public static int _ASM_FSUB(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            double a = cpu.FPr[op.Ra].ps0;
            double b = cpu.FPr[op.Rb].ps0;
            double c = 0;
            // NI mode treats denormalized arithmetic operands as signed zero.
            if ((*cpu.FPSCR & 4) != 0)
            {
                if (Math.Abs(a) < 2.2250738585072014E-308) a = Math.CopySign(0, a);
                if (Math.Abs(b) < 2.2250738585072014E-308) b = Math.CopySign(0, b);
                if (Math.Abs(c) < 2.2250738585072014E-308) c = Math.CopySign(0, c);
            }
            uint raised = 0;
            ulong aBits = BitConverter.DoubleToUInt64Bits(a);
            ulong bBits = BitConverter.DoubleToUInt64Bits(b);
            ulong cBits = BitConverter.DoubleToUInt64Bits(c);
            if ((double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(c) && (cBits & 0x0008000000000000) == 0))
                raised |= 0x01000000;
            if (double.IsInfinity(a) && double.IsInfinity(b) && Math.Sign(a) == Math.Sign(b))
                raised |= 0x00800000;
            double result = a - b;
            double residual = 0;
            if (double.IsFinite(result) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c))
            {
                double operand = -b;
                double virtualOperand = result - a;
                residual = (a - (result - virtualOperand)) + (operand - virtualOperand);
            }
            if (double.IsNaN(result))
            {
                ulong payload = double.IsNaN(a) ? aBits : double.IsNaN(b) ? bBits : double.IsNaN(c) ? cBits : 0x7FF8000000000000;
                result = BitConverter.UInt64BitsToDouble(payload | 0x0008000000000000);
            }
            int rounding = (int)(*cpu.FPSCR & 3);
            double nearest = result;
            if (residual != 0 && double.IsFinite(result))
            {
                if ((rounding == 1 && ((result > 0 && residual < 0) || (result < 0 && residual > 0))) ||
                    (rounding == 2 && residual > 0) || (rounding == 3 && residual < 0))
                    result = residual > 0 ? double.BitIncrement(result) : double.BitDecrement(result);
            }
            bool inexact = residual != 0;
            const double minimumNormal = 2.2250738585072014E-308;
            if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < minimumNormal)
            {
                result = Math.CopySign(0, result);
                inexact = true;
            }
            *cpu.FPSCR &= ~0x00060000u;
            if (inexact)
            {
                raised |= 0x02000000;
                *cpu.FPSCR |= 0x00020000;
                if (Math.Abs(result) > Math.Abs(nearest) || (result == nearest && ((result > 0 && residual < 0) || (result < 0 && residual > 0))))
                    *cpu.FPSCR |= 0x00040000;
                if (Math.Abs(result) < minimumNormal)
                    raised |= 0x08000000;
            }
            if (double.IsInfinity(result) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && (raised & 0x04000000) == 0)
            {
                raised |= 0x12000000;
                *cpu.FPSCR |= 0x00020000;
                if (rounding == 1 || (rounding == 2 && result < 0) || (rounding == 3 && result > 0))
                    result = Math.CopySign(double.MaxValue, result);
            }
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            bool suppress = ((raised & 0x01F80700) != 0 && (*cpu.FPSCR & 0x80) != 0) || ((raised & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0);
            if (!suppress)
            {
                cpu.FPr[op.Rd].ps0 = result;
                ulong resultBits = BitConverter.DoubleToUInt64Bits(result);
                uint classification = double.IsNaN(result) ? 17u : result == 0 ? ((resultBits >> 63) != 0 ? 18u : 2u) :
                    double.IsInfinity(result) ? (result < 0 ? 9u : 5u) :
                    Math.Abs(result) < minimumNormal ? (result < 0 ? 24u : 20u) : (result < 0 ? 8u : 4u);
                *cpu.FPSCR = (*cpu.FPSCR & ~0x0001F000u) | (classification << 12);
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_FSUBS(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            double a = cpu.FPr[op.Ra].ps0;
            double b = cpu.FPr[op.Rb].ps0;
            double c = 0;
            // NI mode treats denormalized arithmetic operands as signed zero.
            if ((*cpu.FPSCR & 4) != 0)
            {
                if (Math.Abs(a) < 1.1754943508222875E-38) a = Math.CopySign(0, a);
                if (Math.Abs(b) < 1.1754943508222875E-38) b = Math.CopySign(0, b);
                if (Math.Abs(c) < 1.1754943508222875E-38) c = Math.CopySign(0, c);
            }
            uint raised = 0;
            ulong aBits = BitConverter.DoubleToUInt64Bits(a);
            ulong bBits = BitConverter.DoubleToUInt64Bits(b);
            ulong cBits = BitConverter.DoubleToUInt64Bits(c);
            if ((double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0) ||
                (double.IsNaN(c) && (cBits & 0x0008000000000000) == 0))
                raised |= 0x01000000;
            if (double.IsInfinity(a) && double.IsInfinity(b) && Math.Sign(a) == Math.Sign(b))
                raised |= 0x00800000;
            double result = a - b;
            double residual = 0;
            if (double.IsFinite(result) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c))
            {
                double operand = -b;
                double virtualOperand = result - a;
                residual = (a - (result - virtualOperand)) + (operand - virtualOperand);
            }
            if (double.IsNaN(result))
            {
                ulong payload = double.IsNaN(a) ? aBits : double.IsNaN(b) ? bBits : double.IsNaN(c) ? cBits : 0x7FF8000000000000;
                result = BitConverter.UInt64BitsToDouble(payload | 0x0008000000000000);
            }
            int rounding = (int)(*cpu.FPSCR & 3);
            double nearest = result;
            bool overflow = double.IsInfinity((float)nearest) && double.IsFinite(nearest);
            result = (float)nearest;
            if (double.IsFinite(nearest) && result != nearest)
            {
                if ((rounding == 1 && Math.Abs(result) > Math.Abs(nearest)) || (rounding == 2 && result < nearest) || (rounding == 3 && result > nearest))
                    result = result > nearest ? float.BitDecrement((float)result) : float.BitIncrement((float)result);
            }
            bool inexact = !double.IsNaN(result) && (result != nearest || residual != 0);
            const double minimumNormal = 1.1754943508222875E-38;
            if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < minimumNormal)
            {
                result = Math.CopySign(0, result);
                inexact = true;
            }
            *cpu.FPSCR &= ~0x00060000u;
            if (inexact)
            {
                raised |= 0x02000000;
                *cpu.FPSCR |= 0x00020000;
                if (Math.Abs(result) > Math.Abs(nearest) || (result == nearest && ((result > 0 && residual < 0) || (result < 0 && residual > 0))))
                    *cpu.FPSCR |= 0x00040000;
                if (Math.Abs(result) < minimumNormal)
                    raised |= 0x08000000;
            }
            if ((overflow || double.IsInfinity(result)) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && (raised & 0x04000000) == 0)
            {
                raised |= 0x12000000;
                *cpu.FPSCR |= 0x00020000;
                if (rounding == 1 || (rounding == 2 && result < 0) || (rounding == 3 && result > 0))
                    result = Math.CopySign(float.MaxValue, result);
            }
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            bool suppress = ((raised & 0x01F80700) != 0 && (*cpu.FPSCR & 0x80) != 0) || ((raised & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0);
            if (!suppress)
            {
                cpu.FPr[op.Rd].ps0 = result;
                if ((cpu.SPr[920] & 0x20000000) != 0)
                    cpu.FPr[op.Rd].ps1 = result;
                ulong resultBits = BitConverter.DoubleToUInt64Bits(result);
                uint classification = double.IsNaN(result) ? 17u : result == 0 ? ((resultBits >> 63) != 0 ? 18u : 2u) :
                    double.IsInfinity(result) ? (result < 0 ? 9u : 5u) :
                    Math.Abs(result) < minimumNormal ? (result < 0 ? 24u : 20u) : (result < 0 ? 8u : 4u);
                *cpu.FPSCR = (*cpu.FPSCR & ~0x0001F000u) | (classification << 12);
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_MCRFS(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            int source = 28 - (op.Ra >> 2) * 4;
            int destination = 28 - (op.Rd >> 2) * 4;
            uint field = (*cpu.FPSCR >> source) & 15;
            *cpu.CR = (*cpu.CR & ~(15u << destination)) | (field << destination);
            *cpu.FPSCR &= ~((15u << source) & 0x9FF80700u);
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            return 0;
        }

        public static int _ASM_MFFS(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            cpu.FPr[op.Rd].u64 = 0xFFF8000000000000 | *cpu.FPSCR;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            return 0;
        }

        public static int _ASM_MTFSB0(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            *cpu.FPSCR &= ~(1u << (31 - op.Rd));
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            return 0;
        }

        public static int _ASM_MTFSB1(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            *cpu.FPSCR |= 1u << (31 - op.Rd);
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            return 0;
        }

        public static int _ASM_MTFSF(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            uint fields = (uint)(((op.Rd & 15) << 4) | (op.Ra >> 1));
            uint mask = 0;
            for (int field = 0; field < 8; field++)
                if ((fields & (1u << field)) != 0)
                    mask |= 15u << (field * 4);
            *cpu.FPSCR = (*cpu.FPSCR & ~mask) | ((uint)cpu.FPr[op.Rb].u64 & mask);
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            return 0;
        }

        public static int _ASM_MTFSFI(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            int shift = 28 - (op.Rd >> 2) * 4;
            *cpu.FPSCR = (*cpu.FPSCR & ~(15u << shift)) | ((uint)(op.Rb >> 1) << shift);
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            return 0;
        }

        //=================================================================== Paired single
        public static int _ASM_PS_ABS(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0x20000000) == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            ulong bits = cpu.FPr[op.Rb].u64;
            ulong first = bits & 0x7FFFFFFFFFFFFFFF;
            bits = cpu.FPr[op.Rb].ps1Bits;
            ulong second = bits & 0x7FFFFFFFFFFFFFFF;
            cpu.FPr[op.Rd].u64 = first;
            cpu.FPr[op.Rd].ps1Bits = second;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            return 0;
        }

        public static int _ASM_PS_ADD(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0x20000000) == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            // Common rendering arithmetic: nearest-even, no enabled FP
            // exceptions, finite inputs and normal single-precision results.
            // Retain the full implementation below for the remaining cases.
            if ((*cpu.FPSCR & 0xFF) == 0)
            {
                double a0 = cpu.FPr[op.Ra].ps0, a1 = cpu.FPr[op.Ra].ps1;
                double b0 = cpu.FPr[op.Rb].ps0, b1 = cpu.FPr[op.Rb].ps1;
                double exact0 = a0 + b0, exact1 = a1 + b1;
                double result0 = (float)exact0, result1 = (float)exact1;
                const double minimumNormal = 1.1754943508222875E-38;
                if (double.IsFinite(a0) && double.IsFinite(a1) &&
                    double.IsFinite(b0) && double.IsFinite(b1) &&
                    double.IsFinite(exact0) && double.IsFinite(exact1) &&
                    double.IsFinite(result0) && double.IsFinite(result1) &&
                    ((exact0 == 0 && result0 == 0) ||
                     (Math.Abs(exact0) >= minimumNormal && Math.Abs(result0) >= minimumNormal)) &&
                    ((exact1 == 0 && result1 == 0) ||
                     (Math.Abs(exact1) >= minimumNormal && Math.Abs(result1) >= minimumNormal)))
                {
                    uint fastRaised = 0, fastFractionFlags = 0;
                    if (result0 != exact0)
                    {
                        fastRaised |= 0x02000000;
                        fastFractionFlags |= 0x00020000;
                        if (Math.Abs(result0) > Math.Abs(exact0)) fastFractionFlags |= 0x00040000;
                    }
                    if (result1 != exact1)
                    {
                        fastRaised |= 0x02000000;
                        fastFractionFlags |= 0x00020000;
                        if (Math.Abs(result1) > Math.Abs(exact1)) fastFractionFlags |= 0x00040000;
                    }
                    uint fpscr = (*cpu.FPSCR & ~0x00060000u) | fastFractionFlags;
                    if ((fastRaised & ~fpscr) != 0) fpscr |= 0x80000000;
                    fpscr |= fastRaised;
                    if ((fpscr & 0x01F80700) != 0) fpscr |= 0x20000000;
                    else fpscr &= ~0x20000000u;
                    fpscr &= ~0x40000000u;
                    uint classification = result0 == 0
                        ? (((*(ulong*)&result0) >> 63) != 0 ? 18u : 2u)
                        : (result0 < 0 ? 8u : 4u);
                    *cpu.FPSCR = (fpscr & ~0x0001F000u) | (classification << 12);
                    cpu.FPr[op.Rd].ps0 = result0;
                    cpu.FPr[op.Rd].ps1 = result1;
                    if (op.Record != 0)
                        *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
                    return 0;
                }
            }
            FloatingRegister sourceA = cpu.FPr[op.Ra];
            FloatingRegister sourceB = cpu.FPr[op.Rb];
            FloatingRegister sourceC = cpu.FPr[op.FC];
            double first = 0;
            double second = 0;
            uint raised = 0;
            uint fractionFlags = 0;
            int rounding = (int)(*cpu.FPSCR & 3);
            for (int element = 0; element < 2; element++)
            {
                double a = element == 0 ? sourceA.ps0 : sourceA.ps1;
                double b = element == 0 ? sourceB.ps0 : sourceB.ps1;
                double c = 0;
                // NI mode treats denormalized arithmetic operands as signed zero.
                if ((*cpu.FPSCR & 4) != 0)
                {
                    if (Math.Abs(a) < 1.1754943508222875E-38) a = Math.CopySign(0, a);
                    if (Math.Abs(b) < 1.1754943508222875E-38) b = Math.CopySign(0, b);
                    if (Math.Abs(c) < 1.1754943508222875E-38) c = Math.CopySign(0, c);
                }
                ulong aBits = BitConverter.DoubleToUInt64Bits(a);
                ulong bBits = BitConverter.DoubleToUInt64Bits(b);
                ulong cBits = BitConverter.DoubleToUInt64Bits(c);
                if ((double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) ||
                    (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0) ||
                    (double.IsNaN(c) && (cBits & 0x0008000000000000) == 0))
                    raised |= 0x01000000;
                if (double.IsInfinity(a) && double.IsInfinity(b) && Math.Sign(a) != Math.Sign(b))
                    raised |= 0x00800000;
                double exact = a + b;
                double result = (float)exact;
                bool overflow = double.IsInfinity(result) && double.IsFinite(exact);
                if (double.IsNaN(result))
                {
                    ulong payload = double.IsNaN(a) ? aBits : double.IsNaN(b) ? bBits : double.IsNaN(c) ? cBits : 0x7FF8000000000000;
                    result = BitConverter.UInt64BitsToDouble(payload | 0x0008000000000000);
                }
                if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < 1.1754943508222875E-38)
                    result = Math.CopySign(0, result);
                if (double.IsFinite(exact) && result != exact)
                {
                    if ((rounding == 1 && Math.Abs(result) > Math.Abs(exact)) || (rounding == 2 && result < exact) || (rounding == 3 && result > exact))
                        result = result > exact ? float.BitDecrement((float)result) : float.BitIncrement((float)result);
                    raised |= 0x02000000;
                    fractionFlags |= 0x00020000;
                    if (Math.Abs(result) > Math.Abs(exact))
                        fractionFlags |= 0x00040000;
                    if (Math.Abs(result) < 1.1754943508222875E-38)
                        raised |= 0x08000000;
                }
                if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < 1.1754943508222875E-38)
                {
                    result = Math.CopySign(0, result);
                    raised |= 0x0A000000;
                    fractionFlags |= 0x00020000;
                }
                if ((overflow || double.IsInfinity(result)) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && (raised & 0x04000000) == 0)
                {
                    raised |= 0x12000000;
                    fractionFlags |= 0x00020000;
                    if (rounding == 1 || (rounding == 2 && result < 0) || (rounding == 3 && result > 0))
                        result = Math.CopySign(float.MaxValue, result);
                }
                if (element == 0)
                    first = result;
                else
                    second = result;
            }
            *cpu.FPSCR = (*cpu.FPSCR & ~0x00060000u) | fractionFlags;
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            bool suppress = ((raised & 0x01F80700) != 0 && (*cpu.FPSCR & 0x80) != 0) || ((raised & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0);
            if (!suppress)
            {
                cpu.FPr[op.Rd].ps0 = first;
                cpu.FPr[op.Rd].ps1 = second;
                double result = first;
                const double minimumNormal = 1.1754943508222875E-38;
                ulong resultBits = BitConverter.DoubleToUInt64Bits(result);
                uint classification = double.IsNaN(result) ? 17u : result == 0 ? ((resultBits >> 63) != 0 ? 18u : 2u) :
                    double.IsInfinity(result) ? (result < 0 ? 9u : 5u) :
                    Math.Abs(result) < minimumNormal ? (result < 0 ? 24u : 20u) : (result < 0 ? 8u : 4u);
                *cpu.FPSCR = (*cpu.FPSCR & ~0x0001F000u) | (classification << 12);
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_PS_CMPO0(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0x20000000) == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            double a = cpu.FPr[op.Ra].ps0;
            double b = cpu.FPr[op.Rb].ps0;
            bool unordered = double.IsNaN(a) || double.IsNaN(b);
            bool signaling = (double.IsNaN(a) && (cpu.FPr[op.Ra].u64 & 0x0008000000000000) == 0) || (double.IsNaN(b) && (cpu.FPr[op.Rb].u64 & 0x0008000000000000) == 0);
            uint raised = signaling ? 0x01000000u : 0;
            if (unordered && (!signaling || (*cpu.FPSCR & 0x80) == 0))
                raised |= 0x00080000;
            uint field = unordered ? 1u : a < b ? 8u : a > b ? 4u : 2u;
            int shift = 28 - (op.Rd >> 2) * 4;
            *cpu.CR = (*cpu.CR & ~(15u << shift)) | (field << shift);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x0000F000u) | (field << 12);
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_PS_CMPO1(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0x20000000) == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            double a = cpu.FPr[op.Ra].ps1;
            double b = cpu.FPr[op.Rb].ps1;
            bool unordered = double.IsNaN(a) || double.IsNaN(b);
            bool signaling = (double.IsNaN(a) && (cpu.FPr[op.Ra].ps1Bits & 0x0008000000000000) == 0) || (double.IsNaN(b) && (cpu.FPr[op.Rb].ps1Bits & 0x0008000000000000) == 0);
            uint raised = signaling ? 0x01000000u : 0;
            if (unordered && (!signaling || (*cpu.FPSCR & 0x80) == 0))
                raised |= 0x00080000;
            uint field = unordered ? 1u : a < b ? 8u : a > b ? 4u : 2u;
            int shift = 28 - (op.Rd >> 2) * 4;
            *cpu.CR = (*cpu.CR & ~(15u << shift)) | (field << shift);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x0000F000u) | (field << 12);
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_PS_CMPU0(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0x20000000) == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            double a = cpu.FPr[op.Ra].ps0;
            double b = cpu.FPr[op.Rb].ps0;
            bool unordered = double.IsNaN(a) || double.IsNaN(b);
            bool signaling = (double.IsNaN(a) && (cpu.FPr[op.Ra].u64 & 0x0008000000000000) == 0) || (double.IsNaN(b) && (cpu.FPr[op.Rb].u64 & 0x0008000000000000) == 0);
            uint raised = signaling ? 0x01000000u : 0;
            uint field = unordered ? 1u : a < b ? 8u : a > b ? 4u : 2u;
            int shift = 28 - (op.Rd >> 2) * 4;
            *cpu.CR = (*cpu.CR & ~(15u << shift)) | (field << shift);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x0000F000u) | (field << 12);
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_PS_CMPU1(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0x20000000) == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            double a = cpu.FPr[op.Ra].ps1;
            double b = cpu.FPr[op.Rb].ps1;
            bool unordered = double.IsNaN(a) || double.IsNaN(b);
            bool signaling = (double.IsNaN(a) && (cpu.FPr[op.Ra].ps1Bits & 0x0008000000000000) == 0) || (double.IsNaN(b) && (cpu.FPr[op.Rb].ps1Bits & 0x0008000000000000) == 0);
            uint raised = signaling ? 0x01000000u : 0;
            uint field = unordered ? 1u : a < b ? 8u : a > b ? 4u : 2u;
            int shift = 28 - (op.Rd >> 2) * 4;
            *cpu.CR = (*cpu.CR & ~(15u << shift)) | (field << shift);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x0000F000u) | (field << 12);
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_PS_DIV(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0x20000000) == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            // Exact normal-range paired arithmetic with nearest-even rounding;
            // nonfinite, subnormal, exceptional and directed-rounding modes
            // still follow the full FPSCR implementation below.
            if ((*cpu.FPSCR & 0xFF) == 0)
            {
                double a0 = cpu.FPr[op.Ra].ps0, a1 = cpu.FPr[op.Ra].ps1;
                double b0 = cpu.FPr[op.Rb].ps0, b1 = cpu.FPr[op.Rb].ps1;
                double c0 = cpu.FPr[op.FC].ps0, c1 = cpu.FPr[op.FC].ps1;
                double exact0 = a0 / b0, exact1 = a1 / b1;
                double result0 = (float)exact0, result1 = (float)exact1;
                const double minimumNormal = 1.1754943508222875E-38;
                if (double.IsFinite(a0) && double.IsFinite(a1) &&
                    double.IsFinite(b0) && double.IsFinite(b1) &&
                    double.IsFinite(c0) && double.IsFinite(c1) &&
                    double.IsFinite(exact0) && double.IsFinite(exact1) &&
                    double.IsFinite(result0) && double.IsFinite(result1) &&
                    ((exact0 == 0 && result0 == 0) ||
                     (Math.Abs(exact0) >= minimumNormal && Math.Abs(result0) >= minimumNormal)) &&
                    ((exact1 == 0 && result1 == 0) ||
                     (Math.Abs(exact1) >= minimumNormal && Math.Abs(result1) >= minimumNormal)))
                {
                    uint fastRaised = 0, fastFractionFlags = 0;
                    if (result0 != exact0)
                    {
                        fastRaised |= 0x02000000;
                        fastFractionFlags |= 0x00020000;
                        if (Math.Abs(result0) > Math.Abs(exact0)) fastFractionFlags |= 0x00040000;
                    }
                    if (result1 != exact1)
                    {
                        fastRaised |= 0x02000000;
                        fastFractionFlags |= 0x00020000;
                        if (Math.Abs(result1) > Math.Abs(exact1)) fastFractionFlags |= 0x00040000;
                    }
                    uint fpscr = (*cpu.FPSCR & ~0x00060000u) | fastFractionFlags;
                    if ((fastRaised & ~fpscr) != 0) fpscr |= 0x80000000;
                    fpscr |= fastRaised;
                    if ((fpscr & 0x01F80700) != 0) fpscr |= 0x20000000;
                    else fpscr &= ~0x20000000u;
                    fpscr &= ~0x40000000u;
                    uint classification = result0 == 0
                        ? (((*(ulong*)&result0) >> 63) != 0 ? 18u : 2u)
                        : (result0 < 0 ? 8u : 4u);
                    *cpu.FPSCR = (fpscr & ~0x0001F000u) | (classification << 12);
                    cpu.FPr[op.Rd].ps0 = result0;
                    cpu.FPr[op.Rd].ps1 = result1;
                    if (op.Record != 0)
                        *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
                    return 0;
                }
            }
            FloatingRegister sourceA = cpu.FPr[op.Ra];
            FloatingRegister sourceB = cpu.FPr[op.Rb];
            FloatingRegister sourceC = cpu.FPr[op.FC];
            double first = 0;
            double second = 0;
            uint raised = 0;
            uint fractionFlags = 0;
            int rounding = (int)(*cpu.FPSCR & 3);
            for (int element = 0; element < 2; element++)
            {
                double a = element == 0 ? sourceA.ps0 : sourceA.ps1;
                double b = element == 0 ? sourceB.ps0 : sourceB.ps1;
                double c = 0;
                // NI mode treats denormalized arithmetic operands as signed zero.
                if ((*cpu.FPSCR & 4) != 0)
                {
                    if (Math.Abs(a) < 1.1754943508222875E-38) a = Math.CopySign(0, a);
                    if (Math.Abs(b) < 1.1754943508222875E-38) b = Math.CopySign(0, b);
                    if (Math.Abs(c) < 1.1754943508222875E-38) c = Math.CopySign(0, c);
                }
                ulong aBits = BitConverter.DoubleToUInt64Bits(a);
                ulong bBits = BitConverter.DoubleToUInt64Bits(b);
                ulong cBits = BitConverter.DoubleToUInt64Bits(c);
                if ((double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) ||
                    (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0) ||
                    (double.IsNaN(c) && (cBits & 0x0008000000000000) == 0))
                    raised |= 0x01000000;
                if (a == 0 && b == 0)
                    raised |= 0x00200000;
                if (double.IsInfinity(a) && double.IsInfinity(b))
                    raised |= 0x00400000;
                if (b == 0 && double.IsFinite(a) && a != 0)
                    raised |= 0x04000000;
                double exact = a / b;
                double result = (float)exact;
                bool overflow = double.IsInfinity(result) && double.IsFinite(exact);
                if (double.IsNaN(result))
                {
                    ulong payload = double.IsNaN(a) ? aBits : double.IsNaN(b) ? bBits : double.IsNaN(c) ? cBits : 0x7FF8000000000000;
                    result = BitConverter.UInt64BitsToDouble(payload | 0x0008000000000000);
                }
                if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < 1.1754943508222875E-38)
                    result = Math.CopySign(0, result);
                if (double.IsFinite(exact) && result != exact)
                {
                    if ((rounding == 1 && Math.Abs(result) > Math.Abs(exact)) || (rounding == 2 && result < exact) || (rounding == 3 && result > exact))
                        result = result > exact ? float.BitDecrement((float)result) : float.BitIncrement((float)result);
                    raised |= 0x02000000;
                    fractionFlags |= 0x00020000;
                    if (Math.Abs(result) > Math.Abs(exact))
                        fractionFlags |= 0x00040000;
                    if (Math.Abs(result) < 1.1754943508222875E-38)
                        raised |= 0x08000000;
                }
                if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < 1.1754943508222875E-38)
                {
                    result = Math.CopySign(0, result);
                    raised |= 0x0A000000;
                    fractionFlags |= 0x00020000;
                }
                if ((overflow || double.IsInfinity(result)) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && (raised & 0x04000000) == 0)
                {
                    raised |= 0x12000000;
                    fractionFlags |= 0x00020000;
                    if (rounding == 1 || (rounding == 2 && result < 0) || (rounding == 3 && result > 0))
                        result = Math.CopySign(float.MaxValue, result);
                }
                if (element == 0)
                    first = result;
                else
                    second = result;
            }
            *cpu.FPSCR = (*cpu.FPSCR & ~0x00060000u) | fractionFlags;
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            bool suppress = ((raised & 0x01F80700) != 0 && (*cpu.FPSCR & 0x80) != 0) || ((raised & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0);
            if (!suppress)
            {
                cpu.FPr[op.Rd].ps0 = first;
                cpu.FPr[op.Rd].ps1 = second;
                double result = first;
                const double minimumNormal = 1.1754943508222875E-38;
                ulong resultBits = BitConverter.DoubleToUInt64Bits(result);
                uint classification = double.IsNaN(result) ? 17u : result == 0 ? ((resultBits >> 63) != 0 ? 18u : 2u) :
                    double.IsInfinity(result) ? (result < 0 ? 9u : 5u) :
                    Math.Abs(result) < minimumNormal ? (result < 0 ? 24u : 20u) : (result < 0 ? 8u : 4u);
                *cpu.FPSCR = (*cpu.FPSCR & ~0x0001F000u) | (classification << 12);
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_PS_MADD(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0x20000000) == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            // Exact normal-range paired arithmetic with nearest-even rounding;
            // nonfinite, subnormal, exceptional and directed-rounding modes
            // still follow the full FPSCR implementation below.
            if ((*cpu.FPSCR & 0xFF) == 0)
            {
                double a0 = cpu.FPr[op.Ra].ps0, a1 = cpu.FPr[op.Ra].ps1;
                double b0 = cpu.FPr[op.Rb].ps0, b1 = cpu.FPr[op.Rb].ps1;
                double c0 = cpu.FPr[op.FC].ps0, c1 = cpu.FPr[op.FC].ps1;
                double exact0 = Math.FusedMultiplyAdd(a0, c0, b0), exact1 = Math.FusedMultiplyAdd(a1, c1, b1);
                double result0 = (float)exact0, result1 = (float)exact1;
                const double minimumNormal = 1.1754943508222875E-38;
                if (double.IsFinite(a0) && double.IsFinite(a1) &&
                    double.IsFinite(b0) && double.IsFinite(b1) &&
                    double.IsFinite(c0) && double.IsFinite(c1) &&
                    double.IsFinite(exact0) && double.IsFinite(exact1) &&
                    double.IsFinite(result0) && double.IsFinite(result1) &&
                    ((exact0 == 0 && result0 == 0) ||
                     (Math.Abs(exact0) >= minimumNormal && Math.Abs(result0) >= minimumNormal)) &&
                    ((exact1 == 0 && result1 == 0) ||
                     (Math.Abs(exact1) >= minimumNormal && Math.Abs(result1) >= minimumNormal)))
                {
                    uint fastRaised = 0, fastFractionFlags = 0;
                    if (result0 != exact0)
                    {
                        fastRaised |= 0x02000000;
                        fastFractionFlags |= 0x00020000;
                        if (Math.Abs(result0) > Math.Abs(exact0)) fastFractionFlags |= 0x00040000;
                    }
                    if (result1 != exact1)
                    {
                        fastRaised |= 0x02000000;
                        fastFractionFlags |= 0x00020000;
                        if (Math.Abs(result1) > Math.Abs(exact1)) fastFractionFlags |= 0x00040000;
                    }
                    uint fpscr = (*cpu.FPSCR & ~0x00060000u) | fastFractionFlags;
                    if ((fastRaised & ~fpscr) != 0) fpscr |= 0x80000000;
                    fpscr |= fastRaised;
                    if ((fpscr & 0x01F80700) != 0) fpscr |= 0x20000000;
                    else fpscr &= ~0x20000000u;
                    fpscr &= ~0x40000000u;
                    uint classification = result0 == 0
                        ? (((*(ulong*)&result0) >> 63) != 0 ? 18u : 2u)
                        : (result0 < 0 ? 8u : 4u);
                    *cpu.FPSCR = (fpscr & ~0x0001F000u) | (classification << 12);
                    cpu.FPr[op.Rd].ps0 = result0;
                    cpu.FPr[op.Rd].ps1 = result1;
                    if (op.Record != 0)
                        *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
                    return 0;
                }
            }
            FloatingRegister sourceA = cpu.FPr[op.Ra];
            FloatingRegister sourceB = cpu.FPr[op.Rb];
            FloatingRegister sourceC = cpu.FPr[op.FC];
            double first = 0;
            double second = 0;
            uint raised = 0;
            uint fractionFlags = 0;
            int rounding = (int)(*cpu.FPSCR & 3);
            for (int element = 0; element < 2; element++)
            {
                double a = element == 0 ? sourceA.ps0 : sourceA.ps1;
                double b = element == 0 ? sourceB.ps0 : sourceB.ps1;
                double c = element == 0 ? sourceC.ps0 : sourceC.ps1;
                // NI mode treats denormalized arithmetic operands as signed zero.
                if ((*cpu.FPSCR & 4) != 0)
                {
                    if (Math.Abs(a) < 1.1754943508222875E-38) a = Math.CopySign(0, a);
                    if (Math.Abs(b) < 1.1754943508222875E-38) b = Math.CopySign(0, b);
                    if (Math.Abs(c) < 1.1754943508222875E-38) c = Math.CopySign(0, c);
                }
                ulong aBits = BitConverter.DoubleToUInt64Bits(a);
                ulong bBits = BitConverter.DoubleToUInt64Bits(b);
                ulong cBits = BitConverter.DoubleToUInt64Bits(c);
                if ((double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) ||
                    (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0) ||
                    (double.IsNaN(c) && (cBits & 0x0008000000000000) == 0))
                    raised |= 0x01000000;
                if ((a == 0 && double.IsInfinity(c)) || (c == 0 && double.IsInfinity(a)))
                    raised |= 0x00100000;
                if ((double.IsInfinity(a) || double.IsInfinity(c)) && a != 0 && c != 0 && !double.IsNaN(a) && !double.IsNaN(c) && double.IsInfinity(b) && Math.Sign(a) * Math.Sign(c) != Math.Sign(b))
                    raised |= 0x00800000;
                double exact = Math.FusedMultiplyAdd(a, c, b);
                double result = (float)exact;
                bool overflow = double.IsInfinity(result) && double.IsFinite(exact);
                if (double.IsNaN(result))
                {
                    ulong payload = double.IsNaN(a) ? aBits : double.IsNaN(b) ? bBits : double.IsNaN(c) ? cBits : 0x7FF8000000000000;
                    result = BitConverter.UInt64BitsToDouble(payload | 0x0008000000000000);
                }
                if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < 1.1754943508222875E-38)
                    result = Math.CopySign(0, result);
                if (double.IsFinite(exact) && result != exact)
                {
                    if ((rounding == 1 && Math.Abs(result) > Math.Abs(exact)) || (rounding == 2 && result < exact) || (rounding == 3 && result > exact))
                        result = result > exact ? float.BitDecrement((float)result) : float.BitIncrement((float)result);
                    raised |= 0x02000000;
                    fractionFlags |= 0x00020000;
                    if (Math.Abs(result) > Math.Abs(exact))
                        fractionFlags |= 0x00040000;
                    if (Math.Abs(result) < 1.1754943508222875E-38)
                        raised |= 0x08000000;
                }
                if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < 1.1754943508222875E-38)
                {
                    result = Math.CopySign(0, result);
                    raised |= 0x0A000000;
                    fractionFlags |= 0x00020000;
                }
                if ((overflow || double.IsInfinity(result)) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && (raised & 0x04000000) == 0)
                {
                    raised |= 0x12000000;
                    fractionFlags |= 0x00020000;
                    if (rounding == 1 || (rounding == 2 && result < 0) || (rounding == 3 && result > 0))
                        result = Math.CopySign(float.MaxValue, result);
                }
                if (element == 0)
                    first = result;
                else
                    second = result;
            }
            *cpu.FPSCR = (*cpu.FPSCR & ~0x00060000u) | fractionFlags;
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            bool suppress = ((raised & 0x01F80700) != 0 && (*cpu.FPSCR & 0x80) != 0) || ((raised & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0);
            if (!suppress)
            {
                cpu.FPr[op.Rd].ps0 = first;
                cpu.FPr[op.Rd].ps1 = second;
                double result = first;
                const double minimumNormal = 1.1754943508222875E-38;
                ulong resultBits = BitConverter.DoubleToUInt64Bits(result);
                uint classification = double.IsNaN(result) ? 17u : result == 0 ? ((resultBits >> 63) != 0 ? 18u : 2u) :
                    double.IsInfinity(result) ? (result < 0 ? 9u : 5u) :
                    Math.Abs(result) < minimumNormal ? (result < 0 ? 24u : 20u) : (result < 0 ? 8u : 4u);
                *cpu.FPSCR = (*cpu.FPSCR & ~0x0001F000u) | (classification << 12);
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_PS_MADDS0(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0x20000000) == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            // Exact normal-range paired arithmetic with nearest-even rounding;
            // nonfinite, subnormal, exceptional and directed-rounding modes
            // still follow the full FPSCR implementation below.
            if ((*cpu.FPSCR & 0xFF) == 0)
            {
                double a0 = cpu.FPr[op.Ra].ps0, a1 = cpu.FPr[op.Ra].ps1;
                double b0 = cpu.FPr[op.Rb].ps0, b1 = cpu.FPr[op.Rb].ps1;
                double c0 = cpu.FPr[op.FC].ps0, c1 = cpu.FPr[op.FC].ps1;
                double exact0 = Math.FusedMultiplyAdd(a0, c0, b0), exact1 = Math.FusedMultiplyAdd(a1, c0, b1);
                double result0 = (float)exact0, result1 = (float)exact1;
                const double minimumNormal = 1.1754943508222875E-38;
                if (double.IsFinite(a0) && double.IsFinite(a1) &&
                    double.IsFinite(b0) && double.IsFinite(b1) &&
                    double.IsFinite(c0) && double.IsFinite(c1) &&
                    double.IsFinite(exact0) && double.IsFinite(exact1) &&
                    double.IsFinite(result0) && double.IsFinite(result1) &&
                    ((exact0 == 0 && result0 == 0) ||
                     (Math.Abs(exact0) >= minimumNormal && Math.Abs(result0) >= minimumNormal)) &&
                    ((exact1 == 0 && result1 == 0) ||
                     (Math.Abs(exact1) >= minimumNormal && Math.Abs(result1) >= minimumNormal)))
                {
                    uint fastRaised = 0, fastFractionFlags = 0;
                    if (result0 != exact0)
                    {
                        fastRaised |= 0x02000000;
                        fastFractionFlags |= 0x00020000;
                        if (Math.Abs(result0) > Math.Abs(exact0)) fastFractionFlags |= 0x00040000;
                    }
                    if (result1 != exact1)
                    {
                        fastRaised |= 0x02000000;
                        fastFractionFlags |= 0x00020000;
                        if (Math.Abs(result1) > Math.Abs(exact1)) fastFractionFlags |= 0x00040000;
                    }
                    uint fpscr = (*cpu.FPSCR & ~0x00060000u) | fastFractionFlags;
                    if ((fastRaised & ~fpscr) != 0) fpscr |= 0x80000000;
                    fpscr |= fastRaised;
                    if ((fpscr & 0x01F80700) != 0) fpscr |= 0x20000000;
                    else fpscr &= ~0x20000000u;
                    fpscr &= ~0x40000000u;
                    uint classification = result0 == 0
                        ? (((*(ulong*)&result0) >> 63) != 0 ? 18u : 2u)
                        : (result0 < 0 ? 8u : 4u);
                    *cpu.FPSCR = (fpscr & ~0x0001F000u) | (classification << 12);
                    cpu.FPr[op.Rd].ps0 = result0;
                    cpu.FPr[op.Rd].ps1 = result1;
                    if (op.Record != 0)
                        *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
                    return 0;
                }
            }
            FloatingRegister sourceA = cpu.FPr[op.Ra];
            FloatingRegister sourceB = cpu.FPr[op.Rb];
            FloatingRegister sourceC = cpu.FPr[op.FC];
            double first = 0;
            double second = 0;
            uint raised = 0;
            uint fractionFlags = 0;
            int rounding = (int)(*cpu.FPSCR & 3);
            for (int element = 0; element < 2; element++)
            {
                double a = element == 0 ? sourceA.ps0 : sourceA.ps1;
                double b = element == 0 ? sourceB.ps0 : sourceB.ps1;
                double c = sourceC.ps0;
                // NI mode treats denormalized arithmetic operands as signed zero.
                if ((*cpu.FPSCR & 4) != 0)
                {
                    if (Math.Abs(a) < 1.1754943508222875E-38) a = Math.CopySign(0, a);
                    if (Math.Abs(b) < 1.1754943508222875E-38) b = Math.CopySign(0, b);
                    if (Math.Abs(c) < 1.1754943508222875E-38) c = Math.CopySign(0, c);
                }
                ulong aBits = BitConverter.DoubleToUInt64Bits(a);
                ulong bBits = BitConverter.DoubleToUInt64Bits(b);
                ulong cBits = BitConverter.DoubleToUInt64Bits(c);
                if ((double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) ||
                    (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0) ||
                    (double.IsNaN(c) && (cBits & 0x0008000000000000) == 0))
                    raised |= 0x01000000;
                if ((a == 0 && double.IsInfinity(c)) || (c == 0 && double.IsInfinity(a)))
                    raised |= 0x00100000;
                if ((double.IsInfinity(a) || double.IsInfinity(c)) && a != 0 && c != 0 && !double.IsNaN(a) && !double.IsNaN(c) && double.IsInfinity(b) && Math.Sign(a) * Math.Sign(c) != Math.Sign(b))
                    raised |= 0x00800000;
                double exact = Math.FusedMultiplyAdd(a, c, b);
                double result = (float)exact;
                bool overflow = double.IsInfinity(result) && double.IsFinite(exact);
                if (double.IsNaN(result))
                {
                    ulong payload = double.IsNaN(a) ? aBits : double.IsNaN(b) ? bBits : double.IsNaN(c) ? cBits : 0x7FF8000000000000;
                    result = BitConverter.UInt64BitsToDouble(payload | 0x0008000000000000);
                }
                if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < 1.1754943508222875E-38)
                    result = Math.CopySign(0, result);
                if (double.IsFinite(exact) && result != exact)
                {
                    if ((rounding == 1 && Math.Abs(result) > Math.Abs(exact)) || (rounding == 2 && result < exact) || (rounding == 3 && result > exact))
                        result = result > exact ? float.BitDecrement((float)result) : float.BitIncrement((float)result);
                    raised |= 0x02000000;
                    fractionFlags |= 0x00020000;
                    if (Math.Abs(result) > Math.Abs(exact))
                        fractionFlags |= 0x00040000;
                    if (Math.Abs(result) < 1.1754943508222875E-38)
                        raised |= 0x08000000;
                }
                if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < 1.1754943508222875E-38)
                {
                    result = Math.CopySign(0, result);
                    raised |= 0x0A000000;
                    fractionFlags |= 0x00020000;
                }
                if ((overflow || double.IsInfinity(result)) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && (raised & 0x04000000) == 0)
                {
                    raised |= 0x12000000;
                    fractionFlags |= 0x00020000;
                    if (rounding == 1 || (rounding == 2 && result < 0) || (rounding == 3 && result > 0))
                        result = Math.CopySign(float.MaxValue, result);
                }
                if (element == 0)
                    first = result;
                else
                    second = result;
            }
            *cpu.FPSCR = (*cpu.FPSCR & ~0x00060000u) | fractionFlags;
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            bool suppress = ((raised & 0x01F80700) != 0 && (*cpu.FPSCR & 0x80) != 0) || ((raised & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0);
            if (!suppress)
            {
                cpu.FPr[op.Rd].ps0 = first;
                cpu.FPr[op.Rd].ps1 = second;
                double result = first;
                const double minimumNormal = 1.1754943508222875E-38;
                ulong resultBits = BitConverter.DoubleToUInt64Bits(result);
                uint classification = double.IsNaN(result) ? 17u : result == 0 ? ((resultBits >> 63) != 0 ? 18u : 2u) :
                    double.IsInfinity(result) ? (result < 0 ? 9u : 5u) :
                    Math.Abs(result) < minimumNormal ? (result < 0 ? 24u : 20u) : (result < 0 ? 8u : 4u);
                *cpu.FPSCR = (*cpu.FPSCR & ~0x0001F000u) | (classification << 12);
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_PS_MADDS1(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0x20000000) == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            // Exact normal-range paired arithmetic with nearest-even rounding;
            // nonfinite, subnormal, exceptional and directed-rounding modes
            // still follow the full FPSCR implementation below.
            if ((*cpu.FPSCR & 0xFF) == 0)
            {
                double a0 = cpu.FPr[op.Ra].ps0, a1 = cpu.FPr[op.Ra].ps1;
                double b0 = cpu.FPr[op.Rb].ps0, b1 = cpu.FPr[op.Rb].ps1;
                double c0 = cpu.FPr[op.FC].ps0, c1 = cpu.FPr[op.FC].ps1;
                double exact0 = Math.FusedMultiplyAdd(a0, c1, b0), exact1 = Math.FusedMultiplyAdd(a1, c1, b1);
                double result0 = (float)exact0, result1 = (float)exact1;
                const double minimumNormal = 1.1754943508222875E-38;
                if (double.IsFinite(a0) && double.IsFinite(a1) &&
                    double.IsFinite(b0) && double.IsFinite(b1) &&
                    double.IsFinite(c0) && double.IsFinite(c1) &&
                    double.IsFinite(exact0) && double.IsFinite(exact1) &&
                    double.IsFinite(result0) && double.IsFinite(result1) &&
                    ((exact0 == 0 && result0 == 0) ||
                     (Math.Abs(exact0) >= minimumNormal && Math.Abs(result0) >= minimumNormal)) &&
                    ((exact1 == 0 && result1 == 0) ||
                     (Math.Abs(exact1) >= minimumNormal && Math.Abs(result1) >= minimumNormal)))
                {
                    uint fastRaised = 0, fastFractionFlags = 0;
                    if (result0 != exact0)
                    {
                        fastRaised |= 0x02000000;
                        fastFractionFlags |= 0x00020000;
                        if (Math.Abs(result0) > Math.Abs(exact0)) fastFractionFlags |= 0x00040000;
                    }
                    if (result1 != exact1)
                    {
                        fastRaised |= 0x02000000;
                        fastFractionFlags |= 0x00020000;
                        if (Math.Abs(result1) > Math.Abs(exact1)) fastFractionFlags |= 0x00040000;
                    }
                    uint fpscr = (*cpu.FPSCR & ~0x00060000u) | fastFractionFlags;
                    if ((fastRaised & ~fpscr) != 0) fpscr |= 0x80000000;
                    fpscr |= fastRaised;
                    if ((fpscr & 0x01F80700) != 0) fpscr |= 0x20000000;
                    else fpscr &= ~0x20000000u;
                    fpscr &= ~0x40000000u;
                    uint classification = result0 == 0
                        ? (((*(ulong*)&result0) >> 63) != 0 ? 18u : 2u)
                        : (result0 < 0 ? 8u : 4u);
                    *cpu.FPSCR = (fpscr & ~0x0001F000u) | (classification << 12);
                    cpu.FPr[op.Rd].ps0 = result0;
                    cpu.FPr[op.Rd].ps1 = result1;
                    if (op.Record != 0)
                        *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
                    return 0;
                }
            }
            FloatingRegister sourceA = cpu.FPr[op.Ra];
            FloatingRegister sourceB = cpu.FPr[op.Rb];
            FloatingRegister sourceC = cpu.FPr[op.FC];
            double first = 0;
            double second = 0;
            uint raised = 0;
            uint fractionFlags = 0;
            int rounding = (int)(*cpu.FPSCR & 3);
            for (int element = 0; element < 2; element++)
            {
                double a = element == 0 ? sourceA.ps0 : sourceA.ps1;
                double b = element == 0 ? sourceB.ps0 : sourceB.ps1;
                double c = sourceC.ps1;
                // NI mode treats denormalized arithmetic operands as signed zero.
                if ((*cpu.FPSCR & 4) != 0)
                {
                    if (Math.Abs(a) < 1.1754943508222875E-38) a = Math.CopySign(0, a);
                    if (Math.Abs(b) < 1.1754943508222875E-38) b = Math.CopySign(0, b);
                    if (Math.Abs(c) < 1.1754943508222875E-38) c = Math.CopySign(0, c);
                }
                ulong aBits = BitConverter.DoubleToUInt64Bits(a);
                ulong bBits = BitConverter.DoubleToUInt64Bits(b);
                ulong cBits = BitConverter.DoubleToUInt64Bits(c);
                if ((double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) ||
                    (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0) ||
                    (double.IsNaN(c) && (cBits & 0x0008000000000000) == 0))
                    raised |= 0x01000000;
                if ((a == 0 && double.IsInfinity(c)) || (c == 0 && double.IsInfinity(a)))
                    raised |= 0x00100000;
                if ((double.IsInfinity(a) || double.IsInfinity(c)) && a != 0 && c != 0 && !double.IsNaN(a) && !double.IsNaN(c) && double.IsInfinity(b) && Math.Sign(a) * Math.Sign(c) != Math.Sign(b))
                    raised |= 0x00800000;
                double exact = Math.FusedMultiplyAdd(a, c, b);
                double result = (float)exact;
                bool overflow = double.IsInfinity(result) && double.IsFinite(exact);
                if (double.IsNaN(result))
                {
                    ulong payload = double.IsNaN(a) ? aBits : double.IsNaN(b) ? bBits : double.IsNaN(c) ? cBits : 0x7FF8000000000000;
                    result = BitConverter.UInt64BitsToDouble(payload | 0x0008000000000000);
                }
                if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < 1.1754943508222875E-38)
                    result = Math.CopySign(0, result);
                if (double.IsFinite(exact) && result != exact)
                {
                    if ((rounding == 1 && Math.Abs(result) > Math.Abs(exact)) || (rounding == 2 && result < exact) || (rounding == 3 && result > exact))
                        result = result > exact ? float.BitDecrement((float)result) : float.BitIncrement((float)result);
                    raised |= 0x02000000;
                    fractionFlags |= 0x00020000;
                    if (Math.Abs(result) > Math.Abs(exact))
                        fractionFlags |= 0x00040000;
                    if (Math.Abs(result) < 1.1754943508222875E-38)
                        raised |= 0x08000000;
                }
                if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < 1.1754943508222875E-38)
                {
                    result = Math.CopySign(0, result);
                    raised |= 0x0A000000;
                    fractionFlags |= 0x00020000;
                }
                if ((overflow || double.IsInfinity(result)) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && (raised & 0x04000000) == 0)
                {
                    raised |= 0x12000000;
                    fractionFlags |= 0x00020000;
                    if (rounding == 1 || (rounding == 2 && result < 0) || (rounding == 3 && result > 0))
                        result = Math.CopySign(float.MaxValue, result);
                }
                if (element == 0)
                    first = result;
                else
                    second = result;
            }
            *cpu.FPSCR = (*cpu.FPSCR & ~0x00060000u) | fractionFlags;
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            bool suppress = ((raised & 0x01F80700) != 0 && (*cpu.FPSCR & 0x80) != 0) || ((raised & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0);
            if (!suppress)
            {
                cpu.FPr[op.Rd].ps0 = first;
                cpu.FPr[op.Rd].ps1 = second;
                double result = first;
                const double minimumNormal = 1.1754943508222875E-38;
                ulong resultBits = BitConverter.DoubleToUInt64Bits(result);
                uint classification = double.IsNaN(result) ? 17u : result == 0 ? ((resultBits >> 63) != 0 ? 18u : 2u) :
                    double.IsInfinity(result) ? (result < 0 ? 9u : 5u) :
                    Math.Abs(result) < minimumNormal ? (result < 0 ? 24u : 20u) : (result < 0 ? 8u : 4u);
                *cpu.FPSCR = (*cpu.FPSCR & ~0x0001F000u) | (classification << 12);
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_PS_MERGE00(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0x20000000) == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            ulong first = cpu.FPr[op.Ra].u64;
            ulong second = cpu.FPr[op.Rb].u64;
            cpu.FPr[op.Rd].u64 = first;
            cpu.FPr[op.Rd].ps1Bits = second;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            return 0;
        }

        public static int _ASM_PS_MERGE01(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0x20000000) == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            ulong first = cpu.FPr[op.Ra].u64;
            ulong second = cpu.FPr[op.Rb].ps1Bits;
            cpu.FPr[op.Rd].u64 = first;
            cpu.FPr[op.Rd].ps1Bits = second;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            return 0;
        }

        public static int _ASM_PS_MERGE10(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0x20000000) == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            ulong first = cpu.FPr[op.Ra].ps1Bits;
            ulong second = cpu.FPr[op.Rb].u64;
            cpu.FPr[op.Rd].u64 = first;
            cpu.FPr[op.Rd].ps1Bits = second;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            return 0;
        }

        public static int _ASM_PS_MERGE11(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0x20000000) == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            ulong first = cpu.FPr[op.Ra].ps1Bits;
            ulong second = cpu.FPr[op.Rb].ps1Bits;
            cpu.FPr[op.Rd].u64 = first;
            cpu.FPr[op.Rd].ps1Bits = second;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            return 0;
        }

        public static int _ASM_PS_MR(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0x20000000) == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            ulong bits = cpu.FPr[op.Rb].u64;
            ulong first = bits;
            bits = cpu.FPr[op.Rb].ps1Bits;
            ulong second = bits;
            cpu.FPr[op.Rd].u64 = first;
            cpu.FPr[op.Rd].ps1Bits = second;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            return 0;
        }

        public static int _ASM_PS_MSUB(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0x20000000) == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            // Exact normal-range paired arithmetic with nearest-even rounding;
            // nonfinite, subnormal, exceptional and directed-rounding modes
            // still follow the full FPSCR implementation below.
            if ((*cpu.FPSCR & 0xFF) == 0)
            {
                double a0 = cpu.FPr[op.Ra].ps0, a1 = cpu.FPr[op.Ra].ps1;
                double b0 = cpu.FPr[op.Rb].ps0, b1 = cpu.FPr[op.Rb].ps1;
                double c0 = cpu.FPr[op.FC].ps0, c1 = cpu.FPr[op.FC].ps1;
                double exact0 = Math.FusedMultiplyAdd(a0, c0, -b0), exact1 = Math.FusedMultiplyAdd(a1, c1, -b1);
                double result0 = (float)exact0, result1 = (float)exact1;
                const double minimumNormal = 1.1754943508222875E-38;
                if (double.IsFinite(a0) && double.IsFinite(a1) &&
                    double.IsFinite(b0) && double.IsFinite(b1) &&
                    double.IsFinite(c0) && double.IsFinite(c1) &&
                    double.IsFinite(exact0) && double.IsFinite(exact1) &&
                    double.IsFinite(result0) && double.IsFinite(result1) &&
                    ((exact0 == 0 && result0 == 0) ||
                     (Math.Abs(exact0) >= minimumNormal && Math.Abs(result0) >= minimumNormal)) &&
                    ((exact1 == 0 && result1 == 0) ||
                     (Math.Abs(exact1) >= minimumNormal && Math.Abs(result1) >= minimumNormal)))
                {
                    uint fastRaised = 0, fastFractionFlags = 0;
                    if (result0 != exact0)
                    {
                        fastRaised |= 0x02000000;
                        fastFractionFlags |= 0x00020000;
                        if (Math.Abs(result0) > Math.Abs(exact0)) fastFractionFlags |= 0x00040000;
                    }
                    if (result1 != exact1)
                    {
                        fastRaised |= 0x02000000;
                        fastFractionFlags |= 0x00020000;
                        if (Math.Abs(result1) > Math.Abs(exact1)) fastFractionFlags |= 0x00040000;
                    }
                    uint fpscr = (*cpu.FPSCR & ~0x00060000u) | fastFractionFlags;
                    if ((fastRaised & ~fpscr) != 0) fpscr |= 0x80000000;
                    fpscr |= fastRaised;
                    if ((fpscr & 0x01F80700) != 0) fpscr |= 0x20000000;
                    else fpscr &= ~0x20000000u;
                    fpscr &= ~0x40000000u;
                    uint classification = result0 == 0
                        ? (((*(ulong*)&result0) >> 63) != 0 ? 18u : 2u)
                        : (result0 < 0 ? 8u : 4u);
                    *cpu.FPSCR = (fpscr & ~0x0001F000u) | (classification << 12);
                    cpu.FPr[op.Rd].ps0 = result0;
                    cpu.FPr[op.Rd].ps1 = result1;
                    if (op.Record != 0)
                        *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
                    return 0;
                }
            }
            FloatingRegister sourceA = cpu.FPr[op.Ra];
            FloatingRegister sourceB = cpu.FPr[op.Rb];
            FloatingRegister sourceC = cpu.FPr[op.FC];
            double first = 0;
            double second = 0;
            uint raised = 0;
            uint fractionFlags = 0;
            int rounding = (int)(*cpu.FPSCR & 3);
            for (int element = 0; element < 2; element++)
            {
                double a = element == 0 ? sourceA.ps0 : sourceA.ps1;
                double b = element == 0 ? sourceB.ps0 : sourceB.ps1;
                double c = element == 0 ? sourceC.ps0 : sourceC.ps1;
                // NI mode treats denormalized arithmetic operands as signed zero.
                if ((*cpu.FPSCR & 4) != 0)
                {
                    if (Math.Abs(a) < 1.1754943508222875E-38) a = Math.CopySign(0, a);
                    if (Math.Abs(b) < 1.1754943508222875E-38) b = Math.CopySign(0, b);
                    if (Math.Abs(c) < 1.1754943508222875E-38) c = Math.CopySign(0, c);
                }
                ulong aBits = BitConverter.DoubleToUInt64Bits(a);
                ulong bBits = BitConverter.DoubleToUInt64Bits(b);
                ulong cBits = BitConverter.DoubleToUInt64Bits(c);
                if ((double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) ||
                    (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0) ||
                    (double.IsNaN(c) && (cBits & 0x0008000000000000) == 0))
                    raised |= 0x01000000;
                if ((a == 0 && double.IsInfinity(c)) || (c == 0 && double.IsInfinity(a)))
                    raised |= 0x00100000;
                if ((double.IsInfinity(a) || double.IsInfinity(c)) && a != 0 && c != 0 && !double.IsNaN(a) && !double.IsNaN(c) && double.IsInfinity(b) && Math.Sign(a) * Math.Sign(c) == Math.Sign(b))
                    raised |= 0x00800000;
                double exact = Math.FusedMultiplyAdd(a, c, -b);
                double result = (float)exact;
                bool overflow = double.IsInfinity(result) && double.IsFinite(exact);
                if (double.IsNaN(result))
                {
                    ulong payload = double.IsNaN(a) ? aBits : double.IsNaN(b) ? bBits : double.IsNaN(c) ? cBits : 0x7FF8000000000000;
                    result = BitConverter.UInt64BitsToDouble(payload | 0x0008000000000000);
                }
                if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < 1.1754943508222875E-38)
                    result = Math.CopySign(0, result);
                if (double.IsFinite(exact) && result != exact)
                {
                    if ((rounding == 1 && Math.Abs(result) > Math.Abs(exact)) || (rounding == 2 && result < exact) || (rounding == 3 && result > exact))
                        result = result > exact ? float.BitDecrement((float)result) : float.BitIncrement((float)result);
                    raised |= 0x02000000;
                    fractionFlags |= 0x00020000;
                    if (Math.Abs(result) > Math.Abs(exact))
                        fractionFlags |= 0x00040000;
                    if (Math.Abs(result) < 1.1754943508222875E-38)
                        raised |= 0x08000000;
                }
                if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < 1.1754943508222875E-38)
                {
                    result = Math.CopySign(0, result);
                    raised |= 0x0A000000;
                    fractionFlags |= 0x00020000;
                }
                if ((overflow || double.IsInfinity(result)) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && (raised & 0x04000000) == 0)
                {
                    raised |= 0x12000000;
                    fractionFlags |= 0x00020000;
                    if (rounding == 1 || (rounding == 2 && result < 0) || (rounding == 3 && result > 0))
                        result = Math.CopySign(float.MaxValue, result);
                }
                if (element == 0)
                    first = result;
                else
                    second = result;
            }
            *cpu.FPSCR = (*cpu.FPSCR & ~0x00060000u) | fractionFlags;
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            bool suppress = ((raised & 0x01F80700) != 0 && (*cpu.FPSCR & 0x80) != 0) || ((raised & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0);
            if (!suppress)
            {
                cpu.FPr[op.Rd].ps0 = first;
                cpu.FPr[op.Rd].ps1 = second;
                double result = first;
                const double minimumNormal = 1.1754943508222875E-38;
                ulong resultBits = BitConverter.DoubleToUInt64Bits(result);
                uint classification = double.IsNaN(result) ? 17u : result == 0 ? ((resultBits >> 63) != 0 ? 18u : 2u) :
                    double.IsInfinity(result) ? (result < 0 ? 9u : 5u) :
                    Math.Abs(result) < minimumNormal ? (result < 0 ? 24u : 20u) : (result < 0 ? 8u : 4u);
                *cpu.FPSCR = (*cpu.FPSCR & ~0x0001F000u) | (classification << 12);
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_PS_MUL(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0x20000000) == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            // Common rendering arithmetic: nearest-even, no enabled FP
            // exceptions, finite inputs and normal single-precision results.
            // Retain the full implementation below for the remaining cases.
            if ((*cpu.FPSCR & 0xFF) == 0)
            {
                double a0 = cpu.FPr[op.Ra].ps0, a1 = cpu.FPr[op.Ra].ps1;
                double b0 = cpu.FPr[op.FC].ps0, b1 = cpu.FPr[op.FC].ps1;
                double exact0 = a0 * b0, exact1 = a1 * b1;
                double result0 = (float)exact0, result1 = (float)exact1;
                const double minimumNormal = 1.1754943508222875E-38;
                if (double.IsFinite(a0) && double.IsFinite(a1) &&
                    double.IsFinite(b0) && double.IsFinite(b1) &&
                    double.IsFinite(exact0) && double.IsFinite(exact1) &&
                    double.IsFinite(result0) && double.IsFinite(result1) &&
                    ((exact0 == 0 && result0 == 0) ||
                     (Math.Abs(exact0) >= minimumNormal && Math.Abs(result0) >= minimumNormal)) &&
                    ((exact1 == 0 && result1 == 0) ||
                     (Math.Abs(exact1) >= minimumNormal && Math.Abs(result1) >= minimumNormal)))
                {
                    uint fastRaised = 0, fastFractionFlags = 0;
                    if (result0 != exact0)
                    {
                        fastRaised |= 0x02000000;
                        fastFractionFlags |= 0x00020000;
                        if (Math.Abs(result0) > Math.Abs(exact0)) fastFractionFlags |= 0x00040000;
                    }
                    if (result1 != exact1)
                    {
                        fastRaised |= 0x02000000;
                        fastFractionFlags |= 0x00020000;
                        if (Math.Abs(result1) > Math.Abs(exact1)) fastFractionFlags |= 0x00040000;
                    }
                    uint fpscr = (*cpu.FPSCR & ~0x00060000u) | fastFractionFlags;
                    if ((fastRaised & ~fpscr) != 0) fpscr |= 0x80000000;
                    fpscr |= fastRaised;
                    if ((fpscr & 0x01F80700) != 0) fpscr |= 0x20000000;
                    else fpscr &= ~0x20000000u;
                    fpscr &= ~0x40000000u;
                    uint classification = result0 == 0
                        ? (((*(ulong*)&result0) >> 63) != 0 ? 18u : 2u)
                        : (result0 < 0 ? 8u : 4u);
                    *cpu.FPSCR = (fpscr & ~0x0001F000u) | (classification << 12);
                    cpu.FPr[op.Rd].ps0 = result0;
                    cpu.FPr[op.Rd].ps1 = result1;
                    if (op.Record != 0)
                        *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
                    return 0;
                }
            }
            FloatingRegister sourceA = cpu.FPr[op.Ra];
            FloatingRegister sourceB = cpu.FPr[op.Rb];
            FloatingRegister sourceC = cpu.FPr[op.FC];
            double first = 0;
            double second = 0;
            uint raised = 0;
            uint fractionFlags = 0;
            int rounding = (int)(*cpu.FPSCR & 3);
            for (int element = 0; element < 2; element++)
            {
                double a = element == 0 ? sourceA.ps0 : sourceA.ps1;
                double b = 0;
                double c = element == 0 ? sourceC.ps0 : sourceC.ps1;
                // NI mode treats denormalized arithmetic operands as signed zero.
                if ((*cpu.FPSCR & 4) != 0)
                {
                    if (Math.Abs(a) < 1.1754943508222875E-38) a = Math.CopySign(0, a);
                    if (Math.Abs(b) < 1.1754943508222875E-38) b = Math.CopySign(0, b);
                    if (Math.Abs(c) < 1.1754943508222875E-38) c = Math.CopySign(0, c);
                }
                ulong aBits = BitConverter.DoubleToUInt64Bits(a);
                ulong bBits = BitConverter.DoubleToUInt64Bits(b);
                ulong cBits = BitConverter.DoubleToUInt64Bits(c);
                if ((double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) ||
                    (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0) ||
                    (double.IsNaN(c) && (cBits & 0x0008000000000000) == 0))
                    raised |= 0x01000000;
                if ((a == 0 && double.IsInfinity(c)) || (c == 0 && double.IsInfinity(a)))
                    raised |= 0x00100000;
            
                double exact = a * c;
                double result = (float)exact;
                bool overflow = double.IsInfinity(result) && double.IsFinite(exact);
                if (double.IsNaN(result))
                {
                    ulong payload = double.IsNaN(a) ? aBits : double.IsNaN(b) ? bBits : double.IsNaN(c) ? cBits : 0x7FF8000000000000;
                    result = BitConverter.UInt64BitsToDouble(payload | 0x0008000000000000);
                }
                if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < 1.1754943508222875E-38)
                    result = Math.CopySign(0, result);
                if (double.IsFinite(exact) && result != exact)
                {
                    if ((rounding == 1 && Math.Abs(result) > Math.Abs(exact)) || (rounding == 2 && result < exact) || (rounding == 3 && result > exact))
                        result = result > exact ? float.BitDecrement((float)result) : float.BitIncrement((float)result);
                    raised |= 0x02000000;
                    fractionFlags |= 0x00020000;
                    if (Math.Abs(result) > Math.Abs(exact))
                        fractionFlags |= 0x00040000;
                    if (Math.Abs(result) < 1.1754943508222875E-38)
                        raised |= 0x08000000;
                }
                if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < 1.1754943508222875E-38)
                {
                    result = Math.CopySign(0, result);
                    raised |= 0x0A000000;
                    fractionFlags |= 0x00020000;
                }
                if ((overflow || double.IsInfinity(result)) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && (raised & 0x04000000) == 0)
                {
                    raised |= 0x12000000;
                    fractionFlags |= 0x00020000;
                    if (rounding == 1 || (rounding == 2 && result < 0) || (rounding == 3 && result > 0))
                        result = Math.CopySign(float.MaxValue, result);
                }
                if (element == 0)
                    first = result;
                else
                    second = result;
            }
            *cpu.FPSCR = (*cpu.FPSCR & ~0x00060000u) | fractionFlags;
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            bool suppress = ((raised & 0x01F80700) != 0 && (*cpu.FPSCR & 0x80) != 0) || ((raised & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0);
            if (!suppress)
            {
                cpu.FPr[op.Rd].ps0 = first;
                cpu.FPr[op.Rd].ps1 = second;
                double result = first;
                const double minimumNormal = 1.1754943508222875E-38;
                ulong resultBits = BitConverter.DoubleToUInt64Bits(result);
                uint classification = double.IsNaN(result) ? 17u : result == 0 ? ((resultBits >> 63) != 0 ? 18u : 2u) :
                    double.IsInfinity(result) ? (result < 0 ? 9u : 5u) :
                    Math.Abs(result) < minimumNormal ? (result < 0 ? 24u : 20u) : (result < 0 ? 8u : 4u);
                *cpu.FPSCR = (*cpu.FPSCR & ~0x0001F000u) | (classification << 12);
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_PS_MULS0(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0x20000000) == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            // Exact normal-range paired arithmetic with nearest-even rounding;
            // nonfinite, subnormal, exceptional and directed-rounding modes
            // still follow the full FPSCR implementation below.
            if ((*cpu.FPSCR & 0xFF) == 0)
            {
                double a0 = cpu.FPr[op.Ra].ps0, a1 = cpu.FPr[op.Ra].ps1;
                double b0 = cpu.FPr[op.Rb].ps0, b1 = cpu.FPr[op.Rb].ps1;
                double c0 = cpu.FPr[op.FC].ps0, c1 = cpu.FPr[op.FC].ps1;
                double exact0 = a0 * c0, exact1 = a1 * c0;
                double result0 = (float)exact0, result1 = (float)exact1;
                const double minimumNormal = 1.1754943508222875E-38;
                if (double.IsFinite(a0) && double.IsFinite(a1) &&
                    double.IsFinite(b0) && double.IsFinite(b1) &&
                    double.IsFinite(c0) && double.IsFinite(c1) &&
                    double.IsFinite(exact0) && double.IsFinite(exact1) &&
                    double.IsFinite(result0) && double.IsFinite(result1) &&
                    ((exact0 == 0 && result0 == 0) ||
                     (Math.Abs(exact0) >= minimumNormal && Math.Abs(result0) >= minimumNormal)) &&
                    ((exact1 == 0 && result1 == 0) ||
                     (Math.Abs(exact1) >= minimumNormal && Math.Abs(result1) >= minimumNormal)))
                {
                    uint fastRaised = 0, fastFractionFlags = 0;
                    if (result0 != exact0)
                    {
                        fastRaised |= 0x02000000;
                        fastFractionFlags |= 0x00020000;
                        if (Math.Abs(result0) > Math.Abs(exact0)) fastFractionFlags |= 0x00040000;
                    }
                    if (result1 != exact1)
                    {
                        fastRaised |= 0x02000000;
                        fastFractionFlags |= 0x00020000;
                        if (Math.Abs(result1) > Math.Abs(exact1)) fastFractionFlags |= 0x00040000;
                    }
                    uint fpscr = (*cpu.FPSCR & ~0x00060000u) | fastFractionFlags;
                    if ((fastRaised & ~fpscr) != 0) fpscr |= 0x80000000;
                    fpscr |= fastRaised;
                    if ((fpscr & 0x01F80700) != 0) fpscr |= 0x20000000;
                    else fpscr &= ~0x20000000u;
                    fpscr &= ~0x40000000u;
                    uint classification = result0 == 0
                        ? (((*(ulong*)&result0) >> 63) != 0 ? 18u : 2u)
                        : (result0 < 0 ? 8u : 4u);
                    *cpu.FPSCR = (fpscr & ~0x0001F000u) | (classification << 12);
                    cpu.FPr[op.Rd].ps0 = result0;
                    cpu.FPr[op.Rd].ps1 = result1;
                    if (op.Record != 0)
                        *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
                    return 0;
                }
            }
            FloatingRegister sourceA = cpu.FPr[op.Ra];
            FloatingRegister sourceB = cpu.FPr[op.Rb];
            FloatingRegister sourceC = cpu.FPr[op.FC];
            double first = 0;
            double second = 0;
            uint raised = 0;
            uint fractionFlags = 0;
            int rounding = (int)(*cpu.FPSCR & 3);
            for (int element = 0; element < 2; element++)
            {
                double a = element == 0 ? sourceA.ps0 : sourceA.ps1;
                double b = 0;
                double c = sourceC.ps0;
                // NI mode treats denormalized arithmetic operands as signed zero.
                if ((*cpu.FPSCR & 4) != 0)
                {
                    if (Math.Abs(a) < 1.1754943508222875E-38) a = Math.CopySign(0, a);
                    if (Math.Abs(b) < 1.1754943508222875E-38) b = Math.CopySign(0, b);
                    if (Math.Abs(c) < 1.1754943508222875E-38) c = Math.CopySign(0, c);
                }
                ulong aBits = BitConverter.DoubleToUInt64Bits(a);
                ulong bBits = BitConverter.DoubleToUInt64Bits(b);
                ulong cBits = BitConverter.DoubleToUInt64Bits(c);
                if ((double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) ||
                    (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0) ||
                    (double.IsNaN(c) && (cBits & 0x0008000000000000) == 0))
                    raised |= 0x01000000;
                if ((a == 0 && double.IsInfinity(c)) || (c == 0 && double.IsInfinity(a)))
                    raised |= 0x00100000;
            
                double exact = a * c;
                double result = (float)exact;
                bool overflow = double.IsInfinity(result) && double.IsFinite(exact);
                if (double.IsNaN(result))
                {
                    ulong payload = double.IsNaN(a) ? aBits : double.IsNaN(b) ? bBits : double.IsNaN(c) ? cBits : 0x7FF8000000000000;
                    result = BitConverter.UInt64BitsToDouble(payload | 0x0008000000000000);
                }
                if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < 1.1754943508222875E-38)
                    result = Math.CopySign(0, result);
                if (double.IsFinite(exact) && result != exact)
                {
                    if ((rounding == 1 && Math.Abs(result) > Math.Abs(exact)) || (rounding == 2 && result < exact) || (rounding == 3 && result > exact))
                        result = result > exact ? float.BitDecrement((float)result) : float.BitIncrement((float)result);
                    raised |= 0x02000000;
                    fractionFlags |= 0x00020000;
                    if (Math.Abs(result) > Math.Abs(exact))
                        fractionFlags |= 0x00040000;
                    if (Math.Abs(result) < 1.1754943508222875E-38)
                        raised |= 0x08000000;
                }
                if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < 1.1754943508222875E-38)
                {
                    result = Math.CopySign(0, result);
                    raised |= 0x0A000000;
                    fractionFlags |= 0x00020000;
                }
                if ((overflow || double.IsInfinity(result)) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && (raised & 0x04000000) == 0)
                {
                    raised |= 0x12000000;
                    fractionFlags |= 0x00020000;
                    if (rounding == 1 || (rounding == 2 && result < 0) || (rounding == 3 && result > 0))
                        result = Math.CopySign(float.MaxValue, result);
                }
                if (element == 0)
                    first = result;
                else
                    second = result;
            }
            *cpu.FPSCR = (*cpu.FPSCR & ~0x00060000u) | fractionFlags;
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            bool suppress = ((raised & 0x01F80700) != 0 && (*cpu.FPSCR & 0x80) != 0) || ((raised & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0);
            if (!suppress)
            {
                cpu.FPr[op.Rd].ps0 = first;
                cpu.FPr[op.Rd].ps1 = second;
                double result = first;
                const double minimumNormal = 1.1754943508222875E-38;
                ulong resultBits = BitConverter.DoubleToUInt64Bits(result);
                uint classification = double.IsNaN(result) ? 17u : result == 0 ? ((resultBits >> 63) != 0 ? 18u : 2u) :
                    double.IsInfinity(result) ? (result < 0 ? 9u : 5u) :
                    Math.Abs(result) < minimumNormal ? (result < 0 ? 24u : 20u) : (result < 0 ? 8u : 4u);
                *cpu.FPSCR = (*cpu.FPSCR & ~0x0001F000u) | (classification << 12);
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_PS_MULS1(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0x20000000) == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            // Exact normal-range paired arithmetic with nearest-even rounding;
            // nonfinite, subnormal, exceptional and directed-rounding modes
            // still follow the full FPSCR implementation below.
            if ((*cpu.FPSCR & 0xFF) == 0)
            {
                double a0 = cpu.FPr[op.Ra].ps0, a1 = cpu.FPr[op.Ra].ps1;
                double b0 = cpu.FPr[op.Rb].ps0, b1 = cpu.FPr[op.Rb].ps1;
                double c0 = cpu.FPr[op.FC].ps0, c1 = cpu.FPr[op.FC].ps1;
                double exact0 = a0 * c1, exact1 = a1 * c1;
                double result0 = (float)exact0, result1 = (float)exact1;
                const double minimumNormal = 1.1754943508222875E-38;
                if (double.IsFinite(a0) && double.IsFinite(a1) &&
                    double.IsFinite(b0) && double.IsFinite(b1) &&
                    double.IsFinite(c0) && double.IsFinite(c1) &&
                    double.IsFinite(exact0) && double.IsFinite(exact1) &&
                    double.IsFinite(result0) && double.IsFinite(result1) &&
                    ((exact0 == 0 && result0 == 0) ||
                     (Math.Abs(exact0) >= minimumNormal && Math.Abs(result0) >= minimumNormal)) &&
                    ((exact1 == 0 && result1 == 0) ||
                     (Math.Abs(exact1) >= minimumNormal && Math.Abs(result1) >= minimumNormal)))
                {
                    uint fastRaised = 0, fastFractionFlags = 0;
                    if (result0 != exact0)
                    {
                        fastRaised |= 0x02000000;
                        fastFractionFlags |= 0x00020000;
                        if (Math.Abs(result0) > Math.Abs(exact0)) fastFractionFlags |= 0x00040000;
                    }
                    if (result1 != exact1)
                    {
                        fastRaised |= 0x02000000;
                        fastFractionFlags |= 0x00020000;
                        if (Math.Abs(result1) > Math.Abs(exact1)) fastFractionFlags |= 0x00040000;
                    }
                    uint fpscr = (*cpu.FPSCR & ~0x00060000u) | fastFractionFlags;
                    if ((fastRaised & ~fpscr) != 0) fpscr |= 0x80000000;
                    fpscr |= fastRaised;
                    if ((fpscr & 0x01F80700) != 0) fpscr |= 0x20000000;
                    else fpscr &= ~0x20000000u;
                    fpscr &= ~0x40000000u;
                    uint classification = result0 == 0
                        ? (((*(ulong*)&result0) >> 63) != 0 ? 18u : 2u)
                        : (result0 < 0 ? 8u : 4u);
                    *cpu.FPSCR = (fpscr & ~0x0001F000u) | (classification << 12);
                    cpu.FPr[op.Rd].ps0 = result0;
                    cpu.FPr[op.Rd].ps1 = result1;
                    if (op.Record != 0)
                        *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
                    return 0;
                }
            }
            FloatingRegister sourceA = cpu.FPr[op.Ra];
            FloatingRegister sourceB = cpu.FPr[op.Rb];
            FloatingRegister sourceC = cpu.FPr[op.FC];
            double first = 0;
            double second = 0;
            uint raised = 0;
            uint fractionFlags = 0;
            int rounding = (int)(*cpu.FPSCR & 3);
            for (int element = 0; element < 2; element++)
            {
                double a = element == 0 ? sourceA.ps0 : sourceA.ps1;
                double b = 0;
                double c = sourceC.ps1;
                // NI mode treats denormalized arithmetic operands as signed zero.
                if ((*cpu.FPSCR & 4) != 0)
                {
                    if (Math.Abs(a) < 1.1754943508222875E-38) a = Math.CopySign(0, a);
                    if (Math.Abs(b) < 1.1754943508222875E-38) b = Math.CopySign(0, b);
                    if (Math.Abs(c) < 1.1754943508222875E-38) c = Math.CopySign(0, c);
                }
                ulong aBits = BitConverter.DoubleToUInt64Bits(a);
                ulong bBits = BitConverter.DoubleToUInt64Bits(b);
                ulong cBits = BitConverter.DoubleToUInt64Bits(c);
                if ((double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) ||
                    (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0) ||
                    (double.IsNaN(c) && (cBits & 0x0008000000000000) == 0))
                    raised |= 0x01000000;
                if ((a == 0 && double.IsInfinity(c)) || (c == 0 && double.IsInfinity(a)))
                    raised |= 0x00100000;
            
                double exact = a * c;
                double result = (float)exact;
                bool overflow = double.IsInfinity(result) && double.IsFinite(exact);
                if (double.IsNaN(result))
                {
                    ulong payload = double.IsNaN(a) ? aBits : double.IsNaN(b) ? bBits : double.IsNaN(c) ? cBits : 0x7FF8000000000000;
                    result = BitConverter.UInt64BitsToDouble(payload | 0x0008000000000000);
                }
                if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < 1.1754943508222875E-38)
                    result = Math.CopySign(0, result);
                if (double.IsFinite(exact) && result != exact)
                {
                    if ((rounding == 1 && Math.Abs(result) > Math.Abs(exact)) || (rounding == 2 && result < exact) || (rounding == 3 && result > exact))
                        result = result > exact ? float.BitDecrement((float)result) : float.BitIncrement((float)result);
                    raised |= 0x02000000;
                    fractionFlags |= 0x00020000;
                    if (Math.Abs(result) > Math.Abs(exact))
                        fractionFlags |= 0x00040000;
                    if (Math.Abs(result) < 1.1754943508222875E-38)
                        raised |= 0x08000000;
                }
                if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < 1.1754943508222875E-38)
                {
                    result = Math.CopySign(0, result);
                    raised |= 0x0A000000;
                    fractionFlags |= 0x00020000;
                }
                if ((overflow || double.IsInfinity(result)) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && (raised & 0x04000000) == 0)
                {
                    raised |= 0x12000000;
                    fractionFlags |= 0x00020000;
                    if (rounding == 1 || (rounding == 2 && result < 0) || (rounding == 3 && result > 0))
                        result = Math.CopySign(float.MaxValue, result);
                }
                if (element == 0)
                    first = result;
                else
                    second = result;
            }
            *cpu.FPSCR = (*cpu.FPSCR & ~0x00060000u) | fractionFlags;
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            bool suppress = ((raised & 0x01F80700) != 0 && (*cpu.FPSCR & 0x80) != 0) || ((raised & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0);
            if (!suppress)
            {
                cpu.FPr[op.Rd].ps0 = first;
                cpu.FPr[op.Rd].ps1 = second;
                double result = first;
                const double minimumNormal = 1.1754943508222875E-38;
                ulong resultBits = BitConverter.DoubleToUInt64Bits(result);
                uint classification = double.IsNaN(result) ? 17u : result == 0 ? ((resultBits >> 63) != 0 ? 18u : 2u) :
                    double.IsInfinity(result) ? (result < 0 ? 9u : 5u) :
                    Math.Abs(result) < minimumNormal ? (result < 0 ? 24u : 20u) : (result < 0 ? 8u : 4u);
                *cpu.FPSCR = (*cpu.FPSCR & ~0x0001F000u) | (classification << 12);
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_PS_NABS(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0x20000000) == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            ulong bits = cpu.FPr[op.Rb].u64;
            ulong first = bits | 0x8000000000000000;
            bits = cpu.FPr[op.Rb].ps1Bits;
            ulong second = bits | 0x8000000000000000;
            cpu.FPr[op.Rd].u64 = first;
            cpu.FPr[op.Rd].ps1Bits = second;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            return 0;
        }

        public static int _ASM_PS_NEG(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0x20000000) == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            ulong bits = cpu.FPr[op.Rb].u64;
            ulong first = bits ^ 0x8000000000000000;
            bits = cpu.FPr[op.Rb].ps1Bits;
            ulong second = bits ^ 0x8000000000000000;
            cpu.FPr[op.Rd].u64 = first;
            cpu.FPr[op.Rd].ps1Bits = second;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            return 0;
        }

        public static int _ASM_PS_NMADD(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0x20000000) == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            // Exact normal-range paired arithmetic with nearest-even rounding;
            // nonfinite, subnormal, exceptional and directed-rounding modes
            // still follow the full FPSCR implementation below.
            if ((*cpu.FPSCR & 0xFF) == 0)
            {
                double a0 = cpu.FPr[op.Ra].ps0, a1 = cpu.FPr[op.Ra].ps1;
                double b0 = cpu.FPr[op.Rb].ps0, b1 = cpu.FPr[op.Rb].ps1;
                double c0 = cpu.FPr[op.FC].ps0, c1 = cpu.FPr[op.FC].ps1;
                double exact0 = -Math.FusedMultiplyAdd(a0, c0, b0), exact1 = -Math.FusedMultiplyAdd(a1, c1, b1);
                double result0 = (float)exact0, result1 = (float)exact1;
                const double minimumNormal = 1.1754943508222875E-38;
                if (double.IsFinite(a0) && double.IsFinite(a1) &&
                    double.IsFinite(b0) && double.IsFinite(b1) &&
                    double.IsFinite(c0) && double.IsFinite(c1) &&
                    double.IsFinite(exact0) && double.IsFinite(exact1) &&
                    double.IsFinite(result0) && double.IsFinite(result1) &&
                    ((exact0 == 0 && result0 == 0) ||
                     (Math.Abs(exact0) >= minimumNormal && Math.Abs(result0) >= minimumNormal)) &&
                    ((exact1 == 0 && result1 == 0) ||
                     (Math.Abs(exact1) >= minimumNormal && Math.Abs(result1) >= minimumNormal)))
                {
                    uint fastRaised = 0, fastFractionFlags = 0;
                    if (result0 != exact0)
                    {
                        fastRaised |= 0x02000000;
                        fastFractionFlags |= 0x00020000;
                        if (Math.Abs(result0) > Math.Abs(exact0)) fastFractionFlags |= 0x00040000;
                    }
                    if (result1 != exact1)
                    {
                        fastRaised |= 0x02000000;
                        fastFractionFlags |= 0x00020000;
                        if (Math.Abs(result1) > Math.Abs(exact1)) fastFractionFlags |= 0x00040000;
                    }
                    uint fpscr = (*cpu.FPSCR & ~0x00060000u) | fastFractionFlags;
                    if ((fastRaised & ~fpscr) != 0) fpscr |= 0x80000000;
                    fpscr |= fastRaised;
                    if ((fpscr & 0x01F80700) != 0) fpscr |= 0x20000000;
                    else fpscr &= ~0x20000000u;
                    fpscr &= ~0x40000000u;
                    uint classification = result0 == 0
                        ? (((*(ulong*)&result0) >> 63) != 0 ? 18u : 2u)
                        : (result0 < 0 ? 8u : 4u);
                    *cpu.FPSCR = (fpscr & ~0x0001F000u) | (classification << 12);
                    cpu.FPr[op.Rd].ps0 = result0;
                    cpu.FPr[op.Rd].ps1 = result1;
                    if (op.Record != 0)
                        *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
                    return 0;
                }
            }
            FloatingRegister sourceA = cpu.FPr[op.Ra];
            FloatingRegister sourceB = cpu.FPr[op.Rb];
            FloatingRegister sourceC = cpu.FPr[op.FC];
            double first = 0;
            double second = 0;
            uint raised = 0;
            uint fractionFlags = 0;
            int rounding = (int)(*cpu.FPSCR & 3);
            for (int element = 0; element < 2; element++)
            {
                double a = element == 0 ? sourceA.ps0 : sourceA.ps1;
                double b = element == 0 ? sourceB.ps0 : sourceB.ps1;
                double c = element == 0 ? sourceC.ps0 : sourceC.ps1;
                // NI mode treats denormalized arithmetic operands as signed zero.
                if ((*cpu.FPSCR & 4) != 0)
                {
                    if (Math.Abs(a) < 1.1754943508222875E-38) a = Math.CopySign(0, a);
                    if (Math.Abs(b) < 1.1754943508222875E-38) b = Math.CopySign(0, b);
                    if (Math.Abs(c) < 1.1754943508222875E-38) c = Math.CopySign(0, c);
                }
                ulong aBits = BitConverter.DoubleToUInt64Bits(a);
                ulong bBits = BitConverter.DoubleToUInt64Bits(b);
                ulong cBits = BitConverter.DoubleToUInt64Bits(c);
                if ((double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) ||
                    (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0) ||
                    (double.IsNaN(c) && (cBits & 0x0008000000000000) == 0))
                    raised |= 0x01000000;
                if ((a == 0 && double.IsInfinity(c)) || (c == 0 && double.IsInfinity(a)))
                    raised |= 0x00100000;
                if ((double.IsInfinity(a) || double.IsInfinity(c)) && a != 0 && c != 0 && !double.IsNaN(a) && !double.IsNaN(c) && double.IsInfinity(b) && Math.Sign(a) * Math.Sign(c) != Math.Sign(b))
                    raised |= 0x00800000;
                double exact = -Math.FusedMultiplyAdd(a, c, b);
                double result = (float)exact;
                bool overflow = double.IsInfinity(result) && double.IsFinite(exact);
                if (double.IsNaN(result))
                {
                    ulong payload = double.IsNaN(a) ? aBits : double.IsNaN(b) ? bBits : double.IsNaN(c) ? cBits : 0x7FF8000000000000;
                    result = BitConverter.UInt64BitsToDouble(payload | 0x0008000000000000);
                }
                if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < 1.1754943508222875E-38)
                    result = Math.CopySign(0, result);
                if (double.IsFinite(exact) && result != exact)
                {
                    if ((rounding == 1 && Math.Abs(result) > Math.Abs(exact)) || (rounding == 2 && result < exact) || (rounding == 3 && result > exact))
                        result = result > exact ? float.BitDecrement((float)result) : float.BitIncrement((float)result);
                    raised |= 0x02000000;
                    fractionFlags |= 0x00020000;
                    if (Math.Abs(result) > Math.Abs(exact))
                        fractionFlags |= 0x00040000;
                    if (Math.Abs(result) < 1.1754943508222875E-38)
                        raised |= 0x08000000;
                }
                if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < 1.1754943508222875E-38)
                {
                    result = Math.CopySign(0, result);
                    raised |= 0x0A000000;
                    fractionFlags |= 0x00020000;
                }
                if ((overflow || double.IsInfinity(result)) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && (raised & 0x04000000) == 0)
                {
                    raised |= 0x12000000;
                    fractionFlags |= 0x00020000;
                    if (rounding == 1 || (rounding == 2 && result < 0) || (rounding == 3 && result > 0))
                        result = Math.CopySign(float.MaxValue, result);
                }
                if (element == 0)
                    first = result;
                else
                    second = result;
            }
            *cpu.FPSCR = (*cpu.FPSCR & ~0x00060000u) | fractionFlags;
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            bool suppress = ((raised & 0x01F80700) != 0 && (*cpu.FPSCR & 0x80) != 0) || ((raised & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0);
            if (!suppress)
            {
                cpu.FPr[op.Rd].ps0 = first;
                cpu.FPr[op.Rd].ps1 = second;
                double result = first;
                const double minimumNormal = 1.1754943508222875E-38;
                ulong resultBits = BitConverter.DoubleToUInt64Bits(result);
                uint classification = double.IsNaN(result) ? 17u : result == 0 ? ((resultBits >> 63) != 0 ? 18u : 2u) :
                    double.IsInfinity(result) ? (result < 0 ? 9u : 5u) :
                    Math.Abs(result) < minimumNormal ? (result < 0 ? 24u : 20u) : (result < 0 ? 8u : 4u);
                *cpu.FPSCR = (*cpu.FPSCR & ~0x0001F000u) | (classification << 12);
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_PS_NMSUB(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0x20000000) == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            // Exact normal-range paired arithmetic with nearest-even rounding;
            // nonfinite, subnormal, exceptional and directed-rounding modes
            // still follow the full FPSCR implementation below.
            if ((*cpu.FPSCR & 0xFF) == 0)
            {
                double a0 = cpu.FPr[op.Ra].ps0, a1 = cpu.FPr[op.Ra].ps1;
                double b0 = cpu.FPr[op.Rb].ps0, b1 = cpu.FPr[op.Rb].ps1;
                double c0 = cpu.FPr[op.FC].ps0, c1 = cpu.FPr[op.FC].ps1;
                double exact0 = -Math.FusedMultiplyAdd(a0, c0, -b0), exact1 = -Math.FusedMultiplyAdd(a1, c1, -b1);
                double result0 = (float)exact0, result1 = (float)exact1;
                const double minimumNormal = 1.1754943508222875E-38;
                if (double.IsFinite(a0) && double.IsFinite(a1) &&
                    double.IsFinite(b0) && double.IsFinite(b1) &&
                    double.IsFinite(c0) && double.IsFinite(c1) &&
                    double.IsFinite(exact0) && double.IsFinite(exact1) &&
                    double.IsFinite(result0) && double.IsFinite(result1) &&
                    ((exact0 == 0 && result0 == 0) ||
                     (Math.Abs(exact0) >= minimumNormal && Math.Abs(result0) >= minimumNormal)) &&
                    ((exact1 == 0 && result1 == 0) ||
                     (Math.Abs(exact1) >= minimumNormal && Math.Abs(result1) >= minimumNormal)))
                {
                    uint fastRaised = 0, fastFractionFlags = 0;
                    if (result0 != exact0)
                    {
                        fastRaised |= 0x02000000;
                        fastFractionFlags |= 0x00020000;
                        if (Math.Abs(result0) > Math.Abs(exact0)) fastFractionFlags |= 0x00040000;
                    }
                    if (result1 != exact1)
                    {
                        fastRaised |= 0x02000000;
                        fastFractionFlags |= 0x00020000;
                        if (Math.Abs(result1) > Math.Abs(exact1)) fastFractionFlags |= 0x00040000;
                    }
                    uint fpscr = (*cpu.FPSCR & ~0x00060000u) | fastFractionFlags;
                    if ((fastRaised & ~fpscr) != 0) fpscr |= 0x80000000;
                    fpscr |= fastRaised;
                    if ((fpscr & 0x01F80700) != 0) fpscr |= 0x20000000;
                    else fpscr &= ~0x20000000u;
                    fpscr &= ~0x40000000u;
                    uint classification = result0 == 0
                        ? (((*(ulong*)&result0) >> 63) != 0 ? 18u : 2u)
                        : (result0 < 0 ? 8u : 4u);
                    *cpu.FPSCR = (fpscr & ~0x0001F000u) | (classification << 12);
                    cpu.FPr[op.Rd].ps0 = result0;
                    cpu.FPr[op.Rd].ps1 = result1;
                    if (op.Record != 0)
                        *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
                    return 0;
                }
            }
            FloatingRegister sourceA = cpu.FPr[op.Ra];
            FloatingRegister sourceB = cpu.FPr[op.Rb];
            FloatingRegister sourceC = cpu.FPr[op.FC];
            double first = 0;
            double second = 0;
            uint raised = 0;
            uint fractionFlags = 0;
            int rounding = (int)(*cpu.FPSCR & 3);
            for (int element = 0; element < 2; element++)
            {
                double a = element == 0 ? sourceA.ps0 : sourceA.ps1;
                double b = element == 0 ? sourceB.ps0 : sourceB.ps1;
                double c = element == 0 ? sourceC.ps0 : sourceC.ps1;
                // NI mode treats denormalized arithmetic operands as signed zero.
                if ((*cpu.FPSCR & 4) != 0)
                {
                    if (Math.Abs(a) < 1.1754943508222875E-38) a = Math.CopySign(0, a);
                    if (Math.Abs(b) < 1.1754943508222875E-38) b = Math.CopySign(0, b);
                    if (Math.Abs(c) < 1.1754943508222875E-38) c = Math.CopySign(0, c);
                }
                ulong aBits = BitConverter.DoubleToUInt64Bits(a);
                ulong bBits = BitConverter.DoubleToUInt64Bits(b);
                ulong cBits = BitConverter.DoubleToUInt64Bits(c);
                if ((double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) ||
                    (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0) ||
                    (double.IsNaN(c) && (cBits & 0x0008000000000000) == 0))
                    raised |= 0x01000000;
                if ((a == 0 && double.IsInfinity(c)) || (c == 0 && double.IsInfinity(a)))
                    raised |= 0x00100000;
                if ((double.IsInfinity(a) || double.IsInfinity(c)) && a != 0 && c != 0 && !double.IsNaN(a) && !double.IsNaN(c) && double.IsInfinity(b) && Math.Sign(a) * Math.Sign(c) == Math.Sign(b))
                    raised |= 0x00800000;
                double exact = -Math.FusedMultiplyAdd(a, c, -b);
                double result = (float)exact;
                bool overflow = double.IsInfinity(result) && double.IsFinite(exact);
                if (double.IsNaN(result))
                {
                    ulong payload = double.IsNaN(a) ? aBits : double.IsNaN(b) ? bBits : double.IsNaN(c) ? cBits : 0x7FF8000000000000;
                    result = BitConverter.UInt64BitsToDouble(payload | 0x0008000000000000);
                }
                if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < 1.1754943508222875E-38)
                    result = Math.CopySign(0, result);
                if (double.IsFinite(exact) && result != exact)
                {
                    if ((rounding == 1 && Math.Abs(result) > Math.Abs(exact)) || (rounding == 2 && result < exact) || (rounding == 3 && result > exact))
                        result = result > exact ? float.BitDecrement((float)result) : float.BitIncrement((float)result);
                    raised |= 0x02000000;
                    fractionFlags |= 0x00020000;
                    if (Math.Abs(result) > Math.Abs(exact))
                        fractionFlags |= 0x00040000;
                    if (Math.Abs(result) < 1.1754943508222875E-38)
                        raised |= 0x08000000;
                }
                if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < 1.1754943508222875E-38)
                {
                    result = Math.CopySign(0, result);
                    raised |= 0x0A000000;
                    fractionFlags |= 0x00020000;
                }
                if ((overflow || double.IsInfinity(result)) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && (raised & 0x04000000) == 0)
                {
                    raised |= 0x12000000;
                    fractionFlags |= 0x00020000;
                    if (rounding == 1 || (rounding == 2 && result < 0) || (rounding == 3 && result > 0))
                        result = Math.CopySign(float.MaxValue, result);
                }
                if (element == 0)
                    first = result;
                else
                    second = result;
            }
            *cpu.FPSCR = (*cpu.FPSCR & ~0x00060000u) | fractionFlags;
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            bool suppress = ((raised & 0x01F80700) != 0 && (*cpu.FPSCR & 0x80) != 0) || ((raised & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0);
            if (!suppress)
            {
                cpu.FPr[op.Rd].ps0 = first;
                cpu.FPr[op.Rd].ps1 = second;
                double result = first;
                const double minimumNormal = 1.1754943508222875E-38;
                ulong resultBits = BitConverter.DoubleToUInt64Bits(result);
                uint classification = double.IsNaN(result) ? 17u : result == 0 ? ((resultBits >> 63) != 0 ? 18u : 2u) :
                    double.IsInfinity(result) ? (result < 0 ? 9u : 5u) :
                    Math.Abs(result) < minimumNormal ? (result < 0 ? 24u : 20u) : (result < 0 ? 8u : 4u);
                *cpu.FPSCR = (*cpu.FPSCR & ~0x0001F000u) | (classification << 12);
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_PS_RES(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0x20000000) == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            FloatingRegister sourceA = cpu.FPr[op.Ra];
            FloatingRegister sourceB = cpu.FPr[op.Rb];
            FloatingRegister sourceC = cpu.FPr[op.FC];
            double first = 0;
            double second = 0;
            uint raised = 0;
            uint fractionFlags = 0;
            int rounding = (int)(*cpu.FPSCR & 3);
            for (int element = 0; element < 2; element++)
            {
                double a = 0;
                double b = element == 0 ? sourceB.ps0 : sourceB.ps1;
                double c = 0;
                // NI mode treats denormalized arithmetic operands as signed zero.
                if ((*cpu.FPSCR & 4) != 0)
                {
                    if (Math.Abs(a) < 1.1754943508222875E-38) a = Math.CopySign(0, a);
                    if (Math.Abs(b) < 1.1754943508222875E-38) b = Math.CopySign(0, b);
                    if (Math.Abs(c) < 1.1754943508222875E-38) c = Math.CopySign(0, c);
                }
                ulong aBits = BitConverter.DoubleToUInt64Bits(a);
                ulong bBits = BitConverter.DoubleToUInt64Bits(b);
                ulong cBits = BitConverter.DoubleToUInt64Bits(c);
                if ((double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) ||
                    (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0) ||
                    (double.IsNaN(c) && (cBits & 0x0008000000000000) == 0))
                    raised |= 0x01000000;
                if (b == 0)
                    raised |= 0x04000000;
            
                double exact = 1.0 / b;
                double result = (float)exact;
                bool overflow = double.IsInfinity(result) && double.IsFinite(exact);
                if (double.IsNaN(result))
                {
                    ulong payload = double.IsNaN(a) ? aBits : double.IsNaN(b) ? bBits : double.IsNaN(c) ? cBits : 0x7FF8000000000000;
                    result = BitConverter.UInt64BitsToDouble(payload | 0x0008000000000000);
                }
                if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < 1.1754943508222875E-38)
                    result = Math.CopySign(0, result);
                if (double.IsFinite(exact) && result != exact)
                {
                    if ((rounding == 1 && Math.Abs(result) > Math.Abs(exact)) || (rounding == 2 && result < exact) || (rounding == 3 && result > exact))
                        result = result > exact ? float.BitDecrement((float)result) : float.BitIncrement((float)result);
                    raised |= 0x02000000;
                    fractionFlags |= 0x00020000;
                    if (Math.Abs(result) > Math.Abs(exact))
                        fractionFlags |= 0x00040000;
                    if (Math.Abs(result) < 1.1754943508222875E-38)
                        raised |= 0x08000000;
                }
                if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < 1.1754943508222875E-38)
                {
                    result = Math.CopySign(0, result);
                    raised |= 0x0A000000;
                    fractionFlags |= 0x00020000;
                }
                if ((overflow || double.IsInfinity(result)) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && (raised & 0x04000000) == 0)
                {
                    raised |= 0x12000000;
                    fractionFlags |= 0x00020000;
                    if (rounding == 1 || (rounding == 2 && result < 0) || (rounding == 3 && result > 0))
                        result = Math.CopySign(float.MaxValue, result);
                }
                if (element == 0)
                    first = result;
                else
                    second = result;
            }
            *cpu.FPSCR = (*cpu.FPSCR & ~0x00060000u) | fractionFlags;
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            bool suppress = ((raised & 0x01F80700) != 0 && (*cpu.FPSCR & 0x80) != 0) || ((raised & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0);
            if (!suppress)
            {
                cpu.FPr[op.Rd].ps0 = first;
                cpu.FPr[op.Rd].ps1 = second;
                double result = first;
                const double minimumNormal = 1.1754943508222875E-38;
                ulong resultBits = BitConverter.DoubleToUInt64Bits(result);
                uint classification = double.IsNaN(result) ? 17u : result == 0 ? ((resultBits >> 63) != 0 ? 18u : 2u) :
                    double.IsInfinity(result) ? (result < 0 ? 9u : 5u) :
                    Math.Abs(result) < minimumNormal ? (result < 0 ? 24u : 20u) : (result < 0 ? 8u : 4u);
                *cpu.FPSCR = (*cpu.FPSCR & ~0x0001F000u) | (classification << 12);
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_PS_RSQRTE(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0x20000000) == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            FloatingRegister sourceA = cpu.FPr[op.Ra];
            FloatingRegister sourceB = cpu.FPr[op.Rb];
            FloatingRegister sourceC = cpu.FPr[op.FC];
            double first = 0;
            double second = 0;
            uint raised = 0;
            uint fractionFlags = 0;
            int rounding = (int)(*cpu.FPSCR & 3);
            for (int element = 0; element < 2; element++)
            {
                double a = 0;
                double b = element == 0 ? sourceB.ps0 : sourceB.ps1;
                double c = 0;
                // NI mode treats denormalized arithmetic operands as signed zero.
                if ((*cpu.FPSCR & 4) != 0)
                {
                    if (Math.Abs(a) < 1.1754943508222875E-38) a = Math.CopySign(0, a);
                    if (Math.Abs(b) < 1.1754943508222875E-38) b = Math.CopySign(0, b);
                    if (Math.Abs(c) < 1.1754943508222875E-38) c = Math.CopySign(0, c);
                }
                ulong aBits = BitConverter.DoubleToUInt64Bits(a);
                ulong bBits = BitConverter.DoubleToUInt64Bits(b);
                ulong cBits = BitConverter.DoubleToUInt64Bits(c);
                if ((double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) ||
                    (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0) ||
                    (double.IsNaN(c) && (cBits & 0x0008000000000000) == 0))
                    raised |= 0x01000000;
                if (b == 0)
                    raised |= 0x04000000;
                if (b < 0)
                    raised |= 0x00000200;
                double exact = 1.0 / Math.Sqrt(b);
                double result = (float)exact;
                bool overflow = double.IsInfinity(result) && double.IsFinite(exact);
                if (double.IsNaN(result))
                {
                    ulong payload = double.IsNaN(a) ? aBits : double.IsNaN(b) ? bBits : double.IsNaN(c) ? cBits : 0x7FF8000000000000;
                    result = BitConverter.UInt64BitsToDouble(payload | 0x0008000000000000);
                }
                if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < 1.1754943508222875E-38)
                    result = Math.CopySign(0, result);
                if (double.IsFinite(exact) && result != exact)
                {
                    if ((rounding == 1 && Math.Abs(result) > Math.Abs(exact)) || (rounding == 2 && result < exact) || (rounding == 3 && result > exact))
                        result = result > exact ? float.BitDecrement((float)result) : float.BitIncrement((float)result);
                    raised |= 0x02000000;
                    fractionFlags |= 0x00020000;
                    if (Math.Abs(result) > Math.Abs(exact))
                        fractionFlags |= 0x00040000;
                    if (Math.Abs(result) < 1.1754943508222875E-38)
                        raised |= 0x08000000;
                }
                if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < 1.1754943508222875E-38)
                {
                    result = Math.CopySign(0, result);
                    raised |= 0x0A000000;
                    fractionFlags |= 0x00020000;
                }
                if ((overflow || double.IsInfinity(result)) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && (raised & 0x04000000) == 0)
                {
                    raised |= 0x12000000;
                    fractionFlags |= 0x00020000;
                    if (rounding == 1 || (rounding == 2 && result < 0) || (rounding == 3 && result > 0))
                        result = Math.CopySign(float.MaxValue, result);
                }
                if (element == 0)
                    first = result;
                else
                    second = result;
            }
            *cpu.FPSCR = (*cpu.FPSCR & ~0x00060000u) | fractionFlags;
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            bool suppress = ((raised & 0x01F80700) != 0 && (*cpu.FPSCR & 0x80) != 0) || ((raised & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0);
            if (!suppress)
            {
                cpu.FPr[op.Rd].ps0 = first;
                cpu.FPr[op.Rd].ps1 = second;
                double result = first;
                const double minimumNormal = 1.1754943508222875E-38;
                ulong resultBits = BitConverter.DoubleToUInt64Bits(result);
                uint classification = double.IsNaN(result) ? 17u : result == 0 ? ((resultBits >> 63) != 0 ? 18u : 2u) :
                    double.IsInfinity(result) ? (result < 0 ? 9u : 5u) :
                    Math.Abs(result) < minimumNormal ? (result < 0 ? 24u : 20u) : (result < 0 ? 8u : 4u);
                *cpu.FPSCR = (*cpu.FPSCR & ~0x0001F000u) | (classification << 12);
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_PS_SEL(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0x20000000) == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            ulong first = cpu.FPr[op.Ra].ps0 >= 0 ? cpu.FPr[op.FC].u64 : cpu.FPr[op.Rb].u64;
            ulong second = cpu.FPr[op.Ra].ps1 >= 0 ? cpu.FPr[op.FC].ps1Bits : cpu.FPr[op.Rb].ps1Bits;
            cpu.FPr[op.Rd].u64 = first;
            cpu.FPr[op.Rd].ps1Bits = second;
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            return 0;
        }

        public static int _ASM_PS_SUB(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0x20000000) == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            // Common rendering arithmetic: nearest-even, no enabled FP
            // exceptions, finite inputs and normal single-precision results.
            // Retain the full implementation below for the remaining cases.
            if ((*cpu.FPSCR & 0xFF) == 0)
            {
                double a0 = cpu.FPr[op.Ra].ps0, a1 = cpu.FPr[op.Ra].ps1;
                double b0 = cpu.FPr[op.Rb].ps0, b1 = cpu.FPr[op.Rb].ps1;
                double exact0 = a0 - b0, exact1 = a1 - b1;
                double result0 = (float)exact0, result1 = (float)exact1;
                const double minimumNormal = 1.1754943508222875E-38;
                if (double.IsFinite(a0) && double.IsFinite(a1) &&
                    double.IsFinite(b0) && double.IsFinite(b1) &&
                    double.IsFinite(exact0) && double.IsFinite(exact1) &&
                    double.IsFinite(result0) && double.IsFinite(result1) &&
                    ((exact0 == 0 && result0 == 0) ||
                     (Math.Abs(exact0) >= minimumNormal && Math.Abs(result0) >= minimumNormal)) &&
                    ((exact1 == 0 && result1 == 0) ||
                     (Math.Abs(exact1) >= minimumNormal && Math.Abs(result1) >= minimumNormal)))
                {
                    uint fastRaised = 0, fastFractionFlags = 0;
                    if (result0 != exact0)
                    {
                        fastRaised |= 0x02000000;
                        fastFractionFlags |= 0x00020000;
                        if (Math.Abs(result0) > Math.Abs(exact0)) fastFractionFlags |= 0x00040000;
                    }
                    if (result1 != exact1)
                    {
                        fastRaised |= 0x02000000;
                        fastFractionFlags |= 0x00020000;
                        if (Math.Abs(result1) > Math.Abs(exact1)) fastFractionFlags |= 0x00040000;
                    }
                    uint fpscr = (*cpu.FPSCR & ~0x00060000u) | fastFractionFlags;
                    if ((fastRaised & ~fpscr) != 0) fpscr |= 0x80000000;
                    fpscr |= fastRaised;
                    if ((fpscr & 0x01F80700) != 0) fpscr |= 0x20000000;
                    else fpscr &= ~0x20000000u;
                    fpscr &= ~0x40000000u;
                    uint classification = result0 == 0
                        ? (((*(ulong*)&result0) >> 63) != 0 ? 18u : 2u)
                        : (result0 < 0 ? 8u : 4u);
                    *cpu.FPSCR = (fpscr & ~0x0001F000u) | (classification << 12);
                    cpu.FPr[op.Rd].ps0 = result0;
                    cpu.FPr[op.Rd].ps1 = result1;
                    if (op.Record != 0)
                        *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
                    return 0;
                }
            }
            FloatingRegister sourceA = cpu.FPr[op.Ra];
            FloatingRegister sourceB = cpu.FPr[op.Rb];
            FloatingRegister sourceC = cpu.FPr[op.FC];
            double first = 0;
            double second = 0;
            uint raised = 0;
            uint fractionFlags = 0;
            int rounding = (int)(*cpu.FPSCR & 3);
            for (int element = 0; element < 2; element++)
            {
                double a = element == 0 ? sourceA.ps0 : sourceA.ps1;
                double b = element == 0 ? sourceB.ps0 : sourceB.ps1;
                double c = 0;
                // NI mode treats denormalized arithmetic operands as signed zero.
                if ((*cpu.FPSCR & 4) != 0)
                {
                    if (Math.Abs(a) < 1.1754943508222875E-38) a = Math.CopySign(0, a);
                    if (Math.Abs(b) < 1.1754943508222875E-38) b = Math.CopySign(0, b);
                    if (Math.Abs(c) < 1.1754943508222875E-38) c = Math.CopySign(0, c);
                }
                ulong aBits = BitConverter.DoubleToUInt64Bits(a);
                ulong bBits = BitConverter.DoubleToUInt64Bits(b);
                ulong cBits = BitConverter.DoubleToUInt64Bits(c);
                if ((double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) ||
                    (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0) ||
                    (double.IsNaN(c) && (cBits & 0x0008000000000000) == 0))
                    raised |= 0x01000000;
                if (double.IsInfinity(a) && double.IsInfinity(b) && Math.Sign(a) == Math.Sign(b))
                    raised |= 0x00800000;
                double exact = a - b;
                double result = (float)exact;
                bool overflow = double.IsInfinity(result) && double.IsFinite(exact);
                if (double.IsNaN(result))
                {
                    ulong payload = double.IsNaN(a) ? aBits : double.IsNaN(b) ? bBits : double.IsNaN(c) ? cBits : 0x7FF8000000000000;
                    result = BitConverter.UInt64BitsToDouble(payload | 0x0008000000000000);
                }
                if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < 1.1754943508222875E-38)
                    result = Math.CopySign(0, result);
                if (double.IsFinite(exact) && result != exact)
                {
                    if ((rounding == 1 && Math.Abs(result) > Math.Abs(exact)) || (rounding == 2 && result < exact) || (rounding == 3 && result > exact))
                        result = result > exact ? float.BitDecrement((float)result) : float.BitIncrement((float)result);
                    raised |= 0x02000000;
                    fractionFlags |= 0x00020000;
                    if (Math.Abs(result) > Math.Abs(exact))
                        fractionFlags |= 0x00040000;
                    if (Math.Abs(result) < 1.1754943508222875E-38)
                        raised |= 0x08000000;
                }
                if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < 1.1754943508222875E-38)
                {
                    result = Math.CopySign(0, result);
                    raised |= 0x0A000000;
                    fractionFlags |= 0x00020000;
                }
                if ((overflow || double.IsInfinity(result)) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && (raised & 0x04000000) == 0)
                {
                    raised |= 0x12000000;
                    fractionFlags |= 0x00020000;
                    if (rounding == 1 || (rounding == 2 && result < 0) || (rounding == 3 && result > 0))
                        result = Math.CopySign(float.MaxValue, result);
                }
                if (element == 0)
                    first = result;
                else
                    second = result;
            }
            *cpu.FPSCR = (*cpu.FPSCR & ~0x00060000u) | fractionFlags;
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            bool suppress = ((raised & 0x01F80700) != 0 && (*cpu.FPSCR & 0x80) != 0) || ((raised & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0);
            if (!suppress)
            {
                cpu.FPr[op.Rd].ps0 = first;
                cpu.FPr[op.Rd].ps1 = second;
                double result = first;
                const double minimumNormal = 1.1754943508222875E-38;
                ulong resultBits = BitConverter.DoubleToUInt64Bits(result);
                uint classification = double.IsNaN(result) ? 17u : result == 0 ? ((resultBits >> 63) != 0 ? 18u : 2u) :
                    double.IsInfinity(result) ? (result < 0 ? 9u : 5u) :
                    Math.Abs(result) < minimumNormal ? (result < 0 ? 24u : 20u) : (result < 0 ? 8u : 4u);
                *cpu.FPSCR = (*cpu.FPSCR & ~0x0001F000u) | (classification << 12);
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_PS_SUM0(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0x20000000) == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            FloatingRegister sourceA = cpu.FPr[op.Ra];
            FloatingRegister sourceB = cpu.FPr[op.Rb];
            FloatingRegister sourceC = cpu.FPr[op.FC];
            double first = 0;
            double second = sourceC.ps1;
            uint raised = 0;
            uint fractionFlags = 0;
            int rounding = (int)(*cpu.FPSCR & 3);
            for (int element = 0; element < 1; element++)
            {
                double a = sourceA.ps0;
                double b = sourceB.ps1;
                double c = 0;
                // NI mode treats denormalized arithmetic operands as signed zero.
                if ((*cpu.FPSCR & 4) != 0)
                {
                    if (Math.Abs(a) < 1.1754943508222875E-38) a = Math.CopySign(0, a);
                    if (Math.Abs(b) < 1.1754943508222875E-38) b = Math.CopySign(0, b);
                    if (Math.Abs(c) < 1.1754943508222875E-38) c = Math.CopySign(0, c);
                }
                ulong aBits = BitConverter.DoubleToUInt64Bits(a);
                ulong bBits = BitConverter.DoubleToUInt64Bits(b);
                ulong cBits = BitConverter.DoubleToUInt64Bits(c);
                if ((double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) ||
                    (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0) ||
                    (double.IsNaN(c) && (cBits & 0x0008000000000000) == 0))
                    raised |= 0x01000000;
                if (double.IsInfinity(a) && double.IsInfinity(b) && Math.Sign(a) != Math.Sign(b))
                    raised |= 0x00800000;
                double exact = a + b;
                double result = (float)exact;
                bool overflow = double.IsInfinity(result) && double.IsFinite(exact);
                if (double.IsNaN(result))
                {
                    ulong payload = double.IsNaN(a) ? aBits : double.IsNaN(b) ? bBits : double.IsNaN(c) ? cBits : 0x7FF8000000000000;
                    result = BitConverter.UInt64BitsToDouble(payload | 0x0008000000000000);
                }
                if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < 1.1754943508222875E-38)
                    result = Math.CopySign(0, result);
                if (double.IsFinite(exact) && result != exact)
                {
                    if ((rounding == 1 && Math.Abs(result) > Math.Abs(exact)) || (rounding == 2 && result < exact) || (rounding == 3 && result > exact))
                        result = result > exact ? float.BitDecrement((float)result) : float.BitIncrement((float)result);
                    raised |= 0x02000000;
                    fractionFlags |= 0x00020000;
                    if (Math.Abs(result) > Math.Abs(exact))
                        fractionFlags |= 0x00040000;
                    if (Math.Abs(result) < 1.1754943508222875E-38)
                        raised |= 0x08000000;
                }
                if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < 1.1754943508222875E-38)
                {
                    result = Math.CopySign(0, result);
                    raised |= 0x0A000000;
                    fractionFlags |= 0x00020000;
                }
                if ((overflow || double.IsInfinity(result)) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && (raised & 0x04000000) == 0)
                {
                    raised |= 0x12000000;
                    fractionFlags |= 0x00020000;
                    if (rounding == 1 || (rounding == 2 && result < 0) || (rounding == 3 && result > 0))
                        result = Math.CopySign(float.MaxValue, result);
                }
                first = result;
            }
            *cpu.FPSCR = (*cpu.FPSCR & ~0x00060000u) | fractionFlags;
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            bool suppress = ((raised & 0x01F80700) != 0 && (*cpu.FPSCR & 0x80) != 0) || ((raised & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0);
            if (!suppress)
            {
                cpu.FPr[op.Rd].ps0 = first;
                cpu.FPr[op.Rd].ps1 = second;
                double result = first;
                const double minimumNormal = 1.1754943508222875E-38;
                ulong resultBits = BitConverter.DoubleToUInt64Bits(result);
                uint classification = double.IsNaN(result) ? 17u : result == 0 ? ((resultBits >> 63) != 0 ? 18u : 2u) :
                    double.IsInfinity(result) ? (result < 0 ? 9u : 5u) :
                    Math.Abs(result) < minimumNormal ? (result < 0 ? 24u : 20u) : (result < 0 ? 8u : 4u);
                *cpu.FPSCR = (*cpu.FPSCR & ~0x0001F000u) | (classification << 12);
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        public static int _ASM_PS_SUM1(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0x20000000) == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            FloatingRegister sourceA = cpu.FPr[op.Ra];
            FloatingRegister sourceB = cpu.FPr[op.Rb];
            FloatingRegister sourceC = cpu.FPr[op.FC];
            double first = sourceC.ps0;
            double second = 0;
            uint raised = 0;
            uint fractionFlags = 0;
            int rounding = (int)(*cpu.FPSCR & 3);
            for (int element = 0; element < 1; element++)
            {
                double a = sourceA.ps0;
                double b = sourceB.ps1;
                double c = 0;
                // NI mode treats denormalized arithmetic operands as signed zero.
                if ((*cpu.FPSCR & 4) != 0)
                {
                    if (Math.Abs(a) < 1.1754943508222875E-38) a = Math.CopySign(0, a);
                    if (Math.Abs(b) < 1.1754943508222875E-38) b = Math.CopySign(0, b);
                    if (Math.Abs(c) < 1.1754943508222875E-38) c = Math.CopySign(0, c);
                }
                ulong aBits = BitConverter.DoubleToUInt64Bits(a);
                ulong bBits = BitConverter.DoubleToUInt64Bits(b);
                ulong cBits = BitConverter.DoubleToUInt64Bits(c);
                if ((double.IsNaN(a) && (aBits & 0x0008000000000000) == 0) ||
                    (double.IsNaN(b) && (bBits & 0x0008000000000000) == 0) ||
                    (double.IsNaN(c) && (cBits & 0x0008000000000000) == 0))
                    raised |= 0x01000000;
                if (double.IsInfinity(a) && double.IsInfinity(b) && Math.Sign(a) != Math.Sign(b))
                    raised |= 0x00800000;
                double exact = a + b;
                double result = (float)exact;
                bool overflow = double.IsInfinity(result) && double.IsFinite(exact);
                if (double.IsNaN(result))
                {
                    ulong payload = double.IsNaN(a) ? aBits : double.IsNaN(b) ? bBits : double.IsNaN(c) ? cBits : 0x7FF8000000000000;
                    result = BitConverter.UInt64BitsToDouble(payload | 0x0008000000000000);
                }
                if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < 1.1754943508222875E-38)
                    result = Math.CopySign(0, result);
                if (double.IsFinite(exact) && result != exact)
                {
                    if ((rounding == 1 && Math.Abs(result) > Math.Abs(exact)) || (rounding == 2 && result < exact) || (rounding == 3 && result > exact))
                        result = result > exact ? float.BitDecrement((float)result) : float.BitIncrement((float)result);
                    raised |= 0x02000000;
                    fractionFlags |= 0x00020000;
                    if (Math.Abs(result) > Math.Abs(exact))
                        fractionFlags |= 0x00040000;
                    if (Math.Abs(result) < 1.1754943508222875E-38)
                        raised |= 0x08000000;
                }
                if ((*cpu.FPSCR & 4) != 0 && result != 0 && Math.Abs(result) < 1.1754943508222875E-38)
                {
                    result = Math.CopySign(0, result);
                    raised |= 0x0A000000;
                    fractionFlags |= 0x00020000;
                }
                if ((overflow || double.IsInfinity(result)) && double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && (raised & 0x04000000) == 0)
                {
                    raised |= 0x12000000;
                    fractionFlags |= 0x00020000;
                    if (rounding == 1 || (rounding == 2 && result < 0) || (rounding == 3 && result > 0))
                        result = Math.CopySign(float.MaxValue, result);
                }
                second = result;
            }
            *cpu.FPSCR = (*cpu.FPSCR & ~0x00060000u) | fractionFlags;
            if ((raised & ~*cpu.FPSCR) != 0)
                *cpu.FPSCR |= 0x80000000;
            *cpu.FPSCR |= raised;
            if ((*cpu.FPSCR & 0x01F80700) != 0)
                *cpu.FPSCR |= 0x20000000;
            else
                *cpu.FPSCR &= ~0x20000000u;
            bool enabled = ((*cpu.FPSCR & 0x20000000) != 0 && (*cpu.FPSCR & 0x80) != 0) ||
                ((*cpu.FPSCR & 0x10000000) != 0 && (*cpu.FPSCR & 0x40) != 0) ||
                ((*cpu.FPSCR & 0x08000000) != 0 && (*cpu.FPSCR & 0x20) != 0) ||
                ((*cpu.FPSCR & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0) ||
                ((*cpu.FPSCR & 0x02000000) != 0 && (*cpu.FPSCR & 8) != 0);
            *cpu.FPSCR = (*cpu.FPSCR & ~0x40000000u) | (enabled ? 0x40000000u : 0);
            bool suppress = ((raised & 0x01F80700) != 0 && (*cpu.FPSCR & 0x80) != 0) || ((raised & 0x04000000) != 0 && (*cpu.FPSCR & 0x10) != 0);
            if (!suppress)
            {
                cpu.FPr[op.Rd].ps0 = first;
                cpu.FPr[op.Rd].ps1 = second;
                double result = second;
                const double minimumNormal = 1.1754943508222875E-38;
                ulong resultBits = BitConverter.DoubleToUInt64Bits(result);
                uint classification = double.IsNaN(result) ? 17u : result == 0 ? ((resultBits >> 63) != 0 ? 18u : 2u) :
                    double.IsInfinity(result) ? (result < 0 ? 9u : 5u) :
                    Math.Abs(result) < minimumNormal ? (result < 0 ? 24u : 20u) : (result < 0 ? 8u : 4u);
                *cpu.FPSCR = (*cpu.FPSCR & ~0x0001F000u) | (classification << 12);
            }
            if (op.Record != 0)
                *cpu.CR = (*cpu.CR & 0xF0FFFFFF) | ((*cpu.FPSCR >> 4) & 0x0F000000);
            if (enabled && (*cpu.MSR & 0x900) != 0)
            {
                cpu.runState->ExceptionCause = 0x00100000;
                return EXC_Program;
            }
            return 0;
        }

        //=================================================================== Floating point loads and stores
        public static int _ASM_LFD(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + unchecked((uint)(int)op.Displacement);
            int result = cpu.tlb.TLB_Read_FPU(cpu, address, op.Rd, 64);
            return result;
        }

        public static int _ASM_LFDU(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if (op.Ra == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + unchecked((uint)(int)op.Displacement);
            int result = cpu.tlb.TLB_Read_FPU(cpu, address, op.Rd, 64);
            if (result == 0)
                cpu.GPr[op.Ra].u32 = address;
            return result;
        }

        public static int _ASM_LFDUX(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if (op.Ra == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32;
            int result = cpu.tlb.TLB_Read_FPU(cpu, address, op.Rd, 64);
            if (result == 0)
                cpu.GPr[op.Ra].u32 = address;
            return result;
        }

        public static int _ASM_LFDX(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32;
            int result = cpu.tlb.TLB_Read_FPU(cpu, address, op.Rd, 64);
            return result;
        }

        public static int _ASM_LFS(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + unchecked((uint)(int)op.Displacement);
            int result = cpu.tlb.TLB_Read_FPU(cpu, address, op.Rd, 32);
            return result;
        }

        public static int _ASM_LFSU(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if (op.Ra == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + unchecked((uint)(int)op.Displacement);
            int result = cpu.tlb.TLB_Read_FPU(cpu, address, op.Rd, 32);
            if (result == 0)
                cpu.GPr[op.Ra].u32 = address;
            return result;
        }

        public static int _ASM_LFSUX(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if (op.Ra == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32;
            int result = cpu.tlb.TLB_Read_FPU(cpu, address, op.Rd, 32);
            if (result == 0)
                cpu.GPr[op.Ra].u32 = address;
            return result;
        }

        public static int _ASM_LFSX(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32;
            int result = cpu.tlb.TLB_Read_FPU(cpu, address, op.Rd, 32);
            return result;
        }

        public static int _ASM_STFD(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + unchecked((uint)(int)op.Displacement);
            int result = cpu.tlb.TLB_Write_FPU(cpu, address, op.Rd, 64);
            return result;
        }

        public static int _ASM_STFDU(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if (op.Ra == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + unchecked((uint)(int)op.Displacement);
            int result = cpu.tlb.TLB_Write_FPU(cpu, address, op.Rd, 64);
            if (result == 0)
                cpu.GPr[op.Ra].u32 = address;
            return result;
        }

        public static int _ASM_STFDUX(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if (op.Ra == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32;
            int result = cpu.tlb.TLB_Write_FPU(cpu, address, op.Rd, 64);
            if (result == 0)
                cpu.GPr[op.Ra].u32 = address;
            return result;
        }

        public static int _ASM_STFDX(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32;
            int result = cpu.tlb.TLB_Write_FPU(cpu, address, op.Rd, 64);
            return result;
        }

        public static int _ASM_STFIWX(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32;
            int result = cpu.tlb.TLB_Write_FPU(cpu, address, op.Rd, -32);
            return result;
        }

        public static int _ASM_STFS(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + unchecked((uint)(int)op.Displacement);
            int result = cpu.tlb.TLB_Write_FPU(cpu, address, op.Rd, 32);
            return result;
        }

        public static int _ASM_STFSU(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if (op.Ra == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + unchecked((uint)(int)op.Displacement);
            int result = cpu.tlb.TLB_Write_FPU(cpu, address, op.Rd, 32);
            if (result == 0)
                cpu.GPr[op.Ra].u32 = address;
            return result;
        }

        public static int _ASM_STFSUX(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if (op.Ra == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32;
            int result = cpu.tlb.TLB_Write_FPU(cpu, address, op.Rd, 32);
            if (result == 0)
                cpu.GPr[op.Ra].u32 = address;
            return result;
        }

        public static int _ASM_STFSX(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32;
            int result = cpu.tlb.TLB_Write_FPU(cpu, address, op.Rd, 32);
            return result;
        }

        //=================================================================== Quantized loads and stores
        public static int _ASM_PSQ_L(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0xA0000000) != 0xA0000000)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + unchecked((uint)((short)(op.Immediate << 4) >> 4));
            int result = cpu.tlb.TLB_Read_PSQ(cpu, address, op.Rd, cpu.SPr[912 + op.GQR] >> 16, op.W != 0 ? 1 : 2);
            return result;
        }

        public static int _ASM_PSQ_LU(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0xA0000000) != 0xA0000000)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            if (op.Ra == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + unchecked((uint)((short)(op.Immediate << 4) >> 4));
            int result = cpu.tlb.TLB_Read_PSQ(cpu, address, op.Rd, cpu.SPr[912 + op.GQR] >> 16, op.W != 0 ? 1 : 2);
            if (result == 0)
                cpu.GPr[op.Ra].u32 = address;
            return result;
        }

        public static int _ASM_PSQ_LUX(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0x20000000) != 0x20000000)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            if (op.Ra == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32;
            int result = cpu.tlb.TLB_Read_PSQ(cpu, address, op.Rd, cpu.SPr[912 + ((op.FC >> 1) & 7)] >> 16, op.OE != 0 ? 1 : 2);
            if (result == 0)
                cpu.GPr[op.Ra].u32 = address;
            return result;
        }

        public static int _ASM_PSQ_LX(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0x20000000) != 0x20000000)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32;
            int result = cpu.tlb.TLB_Read_PSQ(cpu, address, op.Rd, cpu.SPr[912 + ((op.FC >> 1) & 7)] >> 16, op.OE != 0 ? 1 : 2);
            return result;
        }

        public static int _ASM_PSQ_ST(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0xA0000000) != 0xA0000000)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + unchecked((uint)((short)(op.Immediate << 4) >> 4));
            int result = cpu.tlb.TLB_Write_PSQ(cpu, address, op.Rd, cpu.SPr[912 + op.GQR], op.W != 0 ? 1 : 2);
            return result;
        }

        public static int _ASM_PSQ_STU(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0xA0000000) != 0xA0000000)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            if (op.Ra == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + unchecked((uint)((short)(op.Immediate << 4) >> 4));
            int result = cpu.tlb.TLB_Write_PSQ(cpu, address, op.Rd, cpu.SPr[912 + op.GQR], op.W != 0 ? 1 : 2);
            if (result == 0)
                cpu.GPr[op.Ra].u32 = address;
            return result;
        }

        public static int _ASM_PSQ_STUX(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0x20000000) != 0x20000000)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            if (op.Ra == 0)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32;
            int result = cpu.tlb.TLB_Write_PSQ(cpu, address, op.Rd, cpu.SPr[912 + ((op.FC >> 1) & 7)], op.OE != 0 ? 1 : 2);
            if (result == 0)
                cpu.GPr[op.Ra].u32 = address;
            return result;
        }

        public static int _ASM_PSQ_STX(Gekko cpu, ref ICacheEntry op)
        {
            if ((*cpu.MSR & 0x2000) == 0)
                return EXC_FPUUnavailable;
            if ((cpu.SPr[920] & 0x20000000) != 0x20000000)
            {
                cpu.runState->ExceptionCause = 0x00080000;
                return EXC_Program;
            }
            uint address = (op.Ra == 0 ? 0 : cpu.GPr[op.Ra].u32) + cpu.GPr[op.Rb].u32;
            int result = cpu.tlb.TLB_Write_PSQ(cpu, address, op.Rd, cpu.SPr[912 + ((op.FC >> 1) & 7)], op.OE != 0 ? 1 : 2);
            return result;
        }
    }
}
