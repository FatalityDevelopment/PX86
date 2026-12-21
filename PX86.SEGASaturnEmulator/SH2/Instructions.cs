using ISA = PX86.SH2;

namespace PX86.SEGASaturnEmulator.SH2
{
    public unsafe partial class SH2
    {
        private static int _ASM_ADD(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if (i.Form == 0)
                r[i.Reg1].u32 += r[i.Reg0].u32;
            else
                r[i.Reg1].u32 += unchecked((uint)(sbyte)i.Reg0);
            return 0;
        }

        private static int _ASM_ADDC(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            ulong value = (ulong)r[i.Reg1].u32 + r[i.Reg0].u32 + (r[SR].u32 & 1u);
            r[i.Reg1].u32 = (uint)value;
            r[SR].u32 = (r[SR].u32 & ~1u) | (((value >> 32) != 0) ? 1u : 0u);
            return 0;
        }

        private static int _ASM_ADDV(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            long value = (long)(int)r[i.Reg1].u32 + (int)r[i.Reg0].u32;
            r[i.Reg1].u32 = (uint)value;
            r[SR].u32 = (r[SR].u32 & ~1u) | ((value > int.MaxValue || value < int.MinValue) ? 1u : 0u);
            return 0;
        }

        private static int _ASM_AND(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if (i.Form == 0)
                r[i.Reg1].u32 &= r[i.Reg0].u32;
            else
                r[R0].u32 &= i.Reg0;
            return 0;
        }

        private static int _ASM_AND_B(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint address = r[GBR].u32 + r[R0].u32;
            int result = cpu.tlb.TLB_Read(address, 8, out uint value);
            if (result < 0) return result;
            return cpu.tlb.TLB_Write(address, 8, value & i.Reg0);
        }

        private static int _ASM_BF(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if (cpu.runState->InDelaySlot) return UnknownInstruction;
            if ((r[SR].u32 & 1u) == 0)
            {
                cpu.runState->isBranching = ConditionalTransfer;
                cpu.runState->DelayTarget = cpu.Position + 4 + (uint)((sbyte)i.Reg0 * 2);
            }
            return 0;
        }

        private static int _ASM_BF_S(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if (cpu.runState->InDelaySlot) return UnknownInstruction;
            cpu.runState->isBranching = 1;
            cpu.runState->DelayTarget = ((r[SR].u32 & 1u) == 0) ? cpu.Position + 4 + (uint)((sbyte)i.Reg0 * 2) : cpu.Position + 4;
            return 0;
        }

        private static int _ASM_BRA(SH2 cpu, ref ISA.ICacheEntry i)
        {
            if (cpu.runState->InDelaySlot) return UnknownInstruction;
            cpu.runState->isBranching = 1;
            cpu.runState->DelayTarget = cpu.Position + 4 + (uint)((int)(i.Reg0 << 20) >> 19);
            return 0;
        }

        private static int _ASM_BRAF(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if (cpu.runState->InDelaySlot) return UnknownInstruction;
            cpu.runState->isBranching = 1;
            cpu.runState->DelayTarget = cpu.Position + 4 + r[i.Reg0].u32;
            return 0;
        }

        private static int _ASM_BSR(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if (cpu.runState->InDelaySlot) return UnknownInstruction;
            r[PR].u32 = cpu.Position + 4;
            cpu.runState->isBranching = 1;
            cpu.runState->DelayTarget = cpu.Position + 4 + (uint)((int)(i.Reg0 << 20) >> 19);
            return 0;
        }

        private static int _ASM_BSRF(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if (cpu.runState->InDelaySlot) return UnknownInstruction;
            r[PR].u32 = cpu.Position + 4;
            cpu.runState->isBranching = 1;
            cpu.runState->DelayTarget = cpu.Position + 4 + r[i.Reg0].u32;
            return 0;
        }

        private static int _ASM_BT(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if (cpu.runState->InDelaySlot) return UnknownInstruction;
            if ((r[SR].u32 & 1u) == 1)
            {
                cpu.runState->isBranching = ConditionalTransfer;
                cpu.runState->DelayTarget = cpu.Position + 4 + (uint)((sbyte)i.Reg0 * 2);
            }
            return 0;
        }

        private static int _ASM_BT_S(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if (cpu.runState->InDelaySlot) return UnknownInstruction;
            cpu.runState->isBranching = 1;
            cpu.runState->DelayTarget = ((r[SR].u32 & 1u) == 1) ? cpu.Position + 4 + (uint)((sbyte)i.Reg0 * 2) : cpu.Position + 4;
            return 0;
        }

        private static int _ASM_CLRMAC(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[MACH].u32 = r[MACL].u32 = 0;
            return 0;
        }

        private static int _ASM_CLRT(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[SR].u32 &= ~1u;
            return 0;
        }

        private static int _ASM_CMP_EQ(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[SR].u32 = (r[SR].u32 & ~1u) | ((i.Form == 0 ? r[i.Reg1].u32 == r[i.Reg0].u32 : r[R0].u32 == unchecked((uint)(sbyte)i.Reg0)) ? 1u : 0u);
            return 0;
        }

        private static int _ASM_CMP_GE(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[SR].u32 = (r[SR].u32 & ~1u) | (((int)r[i.Reg1].u32 >= (int)r[i.Reg0].u32) ? 1u : 0u);
            return 0;
        }

        private static int _ASM_CMP_GT(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[SR].u32 = (r[SR].u32 & ~1u) | (((int)r[i.Reg1].u32 > (int)r[i.Reg0].u32) ? 1u : 0u);
            return 0;
        }

        private static int _ASM_CMP_HI(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[SR].u32 = (r[SR].u32 & ~1u) | ((r[i.Reg1].u32 > r[i.Reg0].u32) ? 1u : 0u);
            return 0;
        }

        private static int _ASM_CMP_HS(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[SR].u32 = (r[SR].u32 & ~1u) | ((r[i.Reg1].u32 >= r[i.Reg0].u32) ? 1u : 0u);
            return 0;
        }

        private static int _ASM_CMP_PL(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[SR].u32 = (r[SR].u32 & ~1u) | (((int)r[i.Reg0].u32 > 0) ? 1u : 0u);
            return 0;
        }

        private static int _ASM_CMP_PZ(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[SR].u32 = (r[SR].u32 & ~1u) | (((int)r[i.Reg0].u32 >= 0) ? 1u : 0u);
            return 0;
        }

        private static int _ASM_CMP_STR(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint value = r[i.Reg0].u32 ^ r[i.Reg1].u32;
            r[SR].u32 = (r[SR].u32 & ~1u) | ((((value - 0x01010101u) & ~value & 0x80808080u) != 0) ? 1u : 0u);
            return 0;
        }

        private static int _ASM_DIV0S(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint q = r[i.Reg1].u32 >> 31;
            uint m = r[i.Reg0].u32 >> 31;
            r[SR].u32 = (r[SR].u32 & ~0x301u) | (q << 8) | (m << 9) | (q ^ m);
            return 0;
        }

        private static int _ASM_DIV0U(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[SR].u32 &= ~0x301u;
            return 0;
        }

        private static int _ASM_DIV1(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint oldQ = (r[SR].u32 >> 8) & 1;
            uint m = (r[SR].u32 >> 9) & 1;
            uint q = r[i.Reg1].u32 >> 31;
            uint value = (r[i.Reg1].u32 << 1) | (r[SR].u32 & 1u);
            uint next = oldQ == m ? value - r[i.Reg0].u32 : value + r[i.Reg0].u32;
            uint carry = oldQ == m ? (next > value ? 1u : 0u) : (next < value ? 1u : 0u);
            q ^= carry ^ m;
            r[i.Reg1].u32 = next;
            r[SR].u32 = (r[SR].u32 & ~0x101u) | (q << 8) | (q == m ? 1u : 0u);
            return 0;
        }

        private static int _ASM_DMULS_L(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            ulong value = (ulong)((long)(int)r[i.Reg0].u32 * (int)r[i.Reg1].u32);
            r[MACL].u32 = (uint)value;
            r[MACH].u32 = (uint)(value >> 32);
            return 0;
        }

        private static int _ASM_DMULU_L(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            ulong value = (ulong)r[i.Reg0].u32 * r[i.Reg1].u32;
            r[MACL].u32 = (uint)value;
            r[MACH].u32 = (uint)(value >> 32);
            return 0;
        }

        private static int _ASM_DT(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg0].u32--;
            r[SR].u32 = (r[SR].u32 & ~1u) | ((r[i.Reg0].u32 == 0) ? 1u : 0u);
            return 0;
        }

        private static int _ASM_EXTS_B(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg1].u32 = (uint)(sbyte)r[i.Reg0].u32;
            return 0;
        }

        private static int _ASM_EXTS_W(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg1].u32 = (uint)(short)r[i.Reg0].u32;
            return 0;
        }

        private static int _ASM_EXTU_B(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg1].u32 = (byte)r[i.Reg0].u32;
            return 0;
        }

        private static int _ASM_EXTU_W(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg1].u32 = (ushort)r[i.Reg0].u32;
            return 0;
        }

        private static int _ASM_JMP(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if (cpu.runState->InDelaySlot) return UnknownInstruction;
            cpu.runState->isBranching = 1;
            cpu.runState->DelayTarget = r[i.Reg0].u32;
            return 0;
        }

        private static int _ASM_JSR(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if (cpu.runState->InDelaySlot) return UnknownInstruction;
            r[PR].u32 = cpu.Position + 4;
            cpu.runState->isBranching = 1;
            cpu.runState->DelayTarget = r[i.Reg0].u32;
            return 0;
        }

        private static int _ASM_LDC(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            switch (i.Form)
            {
                case 0:
                {
                    uint value = r[i.Reg0].u32;
                    r[SR].u32 = value & 0x3F3u;
                    return 0;
                }
                case 1:
                {
                    uint value = r[i.Reg0].u32;
                    r[GBR].u32 = value;
                    return 0;
                }
                case 2:
                {
                    uint value = r[i.Reg0].u32;
                    r[VBR].u32 = value;
                    return 0;
                }
                default: return UnknownInstruction;
            }
        }

        private static int _ASM_LDC_L(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            switch (i.Form)
            {
                case 0:
                {
                    int result = cpu.tlb.TLB_Read(r[i.Reg0].u32, 32, out uint value);
                    if (result < 0) return result;
                    r[i.Reg0].u32 += 4;
                    r[SR].u32 = value & 0x3F3u;
                    return 0;
                }
                case 1:
                {
                    int result = cpu.tlb.TLB_Read(r[i.Reg0].u32, 32, out uint value);
                    if (result < 0) return result;
                    r[i.Reg0].u32 += 4;
                    r[GBR].u32 = value;
                    return 0;
                }
                case 2:
                {
                    int result = cpu.tlb.TLB_Read(r[i.Reg0].u32, 32, out uint value);
                    if (result < 0) return result;
                    r[i.Reg0].u32 += 4;
                    r[VBR].u32 = value;
                    return 0;
                }
                default: return UnknownInstruction;
            }
        }

        private static int _ASM_LDS(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            switch (i.Form)
            {
                case 0:
                {
                    uint value = r[i.Reg0].u32;
                    r[MACH].u32 = value;
                    return 0;
                }
                case 1:
                {
                    uint value = r[i.Reg0].u32;
                    r[MACL].u32 = value;
                    return 0;
                }
                case 2:
                {
                    uint value = r[i.Reg0].u32;
                    r[PR].u32 = value;
                    return 0;
                }
                default: return UnknownInstruction;
            }
        }

        private static int _ASM_LDS_L(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            switch (i.Form)
            {
                case 0:
                {
                    int result = cpu.tlb.TLB_Read(r[i.Reg0].u32, 32, out uint value);
                    if (result < 0) return result;
                    r[i.Reg0].u32 += 4;
                    r[MACH].u32 = value;
                    return 0;
                }
                case 1:
                {
                    int result = cpu.tlb.TLB_Read(r[i.Reg0].u32, 32, out uint value);
                    if (result < 0) return result;
                    r[i.Reg0].u32 += 4;
                    r[MACL].u32 = value;
                    return 0;
                }
                case 2:
                {
                    int result = cpu.tlb.TLB_Read(r[i.Reg0].u32, 32, out uint value);
                    if (result < 0) return result;
                    r[i.Reg0].u32 += 4;
                    r[PR].u32 = value;
                    return 0;
                }
                default: return UnknownInstruction;
            }
        }

        private static int _ASM_MAC_L(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            int result = cpu.tlb.TLB_Read(r[i.Reg0].u32, 32, out uint left);
            if (result < 0) return result;
            result = cpu.tlb.TLB_Read(r[i.Reg1].u32 + (i.Reg0 == i.Reg1 ? 4u : 0u), 32, out uint right);
            if (result < 0) return result;
            r[i.Reg0].u32 += 4;
            r[i.Reg1].u32 += 4;
            long product = (long)(int)left * (int)right;
            if ((r[SR].u32 & 2) != 0)
            {
                long acc = (long)(short)r[MACH].u32 << 32 | r[MACL].u32;
                long value = Math.Clamp(acc + product, -(1L << 47), (1L << 47) - 1);
                r[MACL].u32 = (uint)value;
                r[MACH].u32 = (uint)(value >> 32);
            }
            else
            {
                long value = ((long)r[MACH].s32 << 32 | r[MACL].u32) + product;
                r[MACL].u32 = (uint)value;
                r[MACH].u32 = (uint)(value >> 32);
            }
            return 0;
        }

        private static int _ASM_MAC_W(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            int result = cpu.tlb.TLB_Read(r[i.Reg0].u32, 16, out uint left);
            if (result < 0) return result;
            result = cpu.tlb.TLB_Read(r[i.Reg1].u32 + (i.Reg0 == i.Reg1 ? 2u : 0u), 16, out uint right);
            if (result < 0) return result;
            r[i.Reg0].u32 += 2;
            r[i.Reg1].u32 += 2;
            long product = (long)(short)left * (short)right;
            if ((r[SR].u32 & 2) != 0)
            {
                long acc = (int)r[MACL].u32;
                long value = Math.Clamp(acc + product, int.MinValue, int.MaxValue);
                r[MACL].u32 = (uint)value;
                
            }
            else
            {
                long value = ((long)r[MACH].s32 << 32 | r[MACL].u32) + product;
                r[MACL].u32 = (uint)value;
                r[MACH].u32 = (uint)(value >> 32);
            }
            return 0;
        }

        private static int _ASM_MOV(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg1].u32 = i.Form == 0 ? r[i.Reg0].u32 : unchecked((uint)(sbyte)i.Reg0);
            return 0;
        }

        private static int _ASM_MOV_B(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            switch (i.Form)
            {
                case 0:
                {
                    return cpu.tlb.TLB_Write(r[R0].u32 + r[i.Reg1].u32, 8, r[i.Reg0].u32);
                }
                case 1:
                {
                    int result = cpu.tlb.TLB_Read(r[R0].u32 + r[i.Reg0].u32, 8, out uint value);
                    if (result < 0) return result;
                    r[i.Reg1].u32 = (uint)(sbyte)value;
                    return 0;
                }
                case 2:
                {
                    return cpu.tlb.TLB_Write(r[i.Reg1].u32, 8, r[i.Reg0].u32);
                }
                case 3:
                {
                    uint address = r[i.Reg1].u32 - 1u;
                    int result = cpu.tlb.TLB_Write(address, 8, r[i.Reg0].u32);
                    if (result < 0) return result;
                    r[i.Reg1].u32 = address;
                    return result;
                }
                case 4:
                {
                    int result = cpu.tlb.TLB_Read(r[i.Reg0].u32, 8, out uint value);
                    if (result < 0) return result;
                    r[i.Reg1].u32 = (uint)(sbyte)value;
                    return 0;
                }
                case 5:
                {
                    int result = cpu.tlb.TLB_Read(r[i.Reg0].u32, 8, out uint value);
                    if (result < 0) return result;
                    if (i.Reg0 != i.Reg1) r[i.Reg0].u32 += 1;
                    r[i.Reg1].u32 = (uint)(sbyte)value;
                    return 0;
                }
                case 6:
                {
                    return cpu.tlb.TLB_Write(r[i.Reg1].u32 + i.Reg0 * 1, 8, r[R0].u32);
                }
                case 7:
                {
                    int result = cpu.tlb.TLB_Read(r[i.Reg1].u32 + i.Reg0 * 1, 8, out uint value);
                    if (result < 0) return result;
                    r[R0].u32 = (uint)(sbyte)value;
                    return 0;
                }
                case 8:
                {
                    return cpu.tlb.TLB_Write(r[GBR].u32 + i.Reg0 * 1, 8, r[R0].u32);
                }
                case 9:
                {
                    int result = cpu.tlb.TLB_Read(r[GBR].u32 + i.Reg0 * 1, 8, out uint value);
                    if (result < 0) return result;
                    r[R0].u32 = (uint)(sbyte)value;
                    return 0;
                }
                default: return UnknownInstruction;
            }
        }

        private static int _ASM_MOV_L(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint pcBase = cpu.runState->InDelaySlot ? cpu.runState->DelayTarget + 2 : cpu.Position + 4;
            switch (i.Form)
            {
                case 0:
                {
                    return cpu.tlb.TLB_Write(r[R0].u32 + r[i.Reg1].u32, 32, r[i.Reg0].u32);
                }
                case 1:
                {
                    int result = cpu.tlb.TLB_Read(r[R0].u32 + r[i.Reg0].u32, 32, out uint value);
                    if (result < 0) return result;
                    r[i.Reg1].u32 = value;
                    return 0;
                }
                case 2:
                {
                    return cpu.tlb.TLB_Write(r[i.Reg1].u32, 32, r[i.Reg0].u32);
                }
                case 3:
                {
                    uint address = r[i.Reg1].u32 - 4u;
                    int result = cpu.tlb.TLB_Write(address, 32, r[i.Reg0].u32);
                    if (result < 0) return result;
                    r[i.Reg1].u32 = address;
                    return result;
                }
                case 4:
                {
                    int result = cpu.tlb.TLB_Read(r[i.Reg0].u32, 32, out uint value);
                    if (result < 0) return result;
                    r[i.Reg1].u32 = value;
                    return 0;
                }
                case 5:
                {
                    int result = cpu.tlb.TLB_Read(r[i.Reg0].u32, 32, out uint value);
                    if (result < 0) return result;
                    if (i.Reg0 != i.Reg1) r[i.Reg0].u32 += 4;
                    r[i.Reg1].u32 = value;
                    return 0;
                }
                case 6:
                {
                    return cpu.tlb.TLB_Write(r[i.Reg2].u32 + i.Reg1 * 4, 32, r[i.Reg0].u32);
                }
                case 7:
                {
                    int result = cpu.tlb.TLB_Read(r[i.Reg1].u32 + i.Reg0 * 4, 32, out uint value);
                    if (result < 0) return result;
                    r[i.Reg2].u32 = value;
                    return 0;
                }
                case 8:
                {
                    int result = cpu.tlb.TLB_Read((pcBase & ~3u) + i.Reg0 * 4, 32, out uint value);
                    if (result < 0) return result;
                    r[i.Reg1].u32 = value;
                    return 0;
                }
                case 9:
                {
                    return cpu.tlb.TLB_Write(r[GBR].u32 + i.Reg0 * 4, 32, r[R0].u32);
                }
                case 10:
                {
                    int result = cpu.tlb.TLB_Read(r[GBR].u32 + i.Reg0 * 4, 32, out uint value);
                    if (result < 0) return result;
                    r[R0].u32 = value;
                    return 0;
                }
                default: return UnknownInstruction;
            }
        }

        private static int _ASM_MOV_W(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint pcBase = cpu.runState->InDelaySlot ? cpu.runState->DelayTarget + 2 : cpu.Position + 4;
            switch (i.Form)
            {
                case 0:
                {
                    return cpu.tlb.TLB_Write(r[R0].u32 + r[i.Reg1].u32, 16, r[i.Reg0].u32);
                }
                case 1:
                {
                    int result = cpu.tlb.TLB_Read(r[R0].u32 + r[i.Reg0].u32, 16, out uint value);
                    if (result < 0) return result;
                    r[i.Reg1].u32 = (uint)(short)value;
                    return 0;
                }
                case 2:
                {
                    return cpu.tlb.TLB_Write(r[i.Reg1].u32, 16, r[i.Reg0].u32);
                }
                case 3:
                {
                    uint address = r[i.Reg1].u32 - 2u;
                    int result = cpu.tlb.TLB_Write(address, 16, r[i.Reg0].u32);
                    if (result < 0) return result;
                    r[i.Reg1].u32 = address;
                    return result;
                }
                case 4:
                {
                    int result = cpu.tlb.TLB_Read(r[i.Reg0].u32, 16, out uint value);
                    if (result < 0) return result;
                    r[i.Reg1].u32 = (uint)(short)value;
                    return 0;
                }
                case 5:
                {
                    int result = cpu.tlb.TLB_Read(r[i.Reg0].u32, 16, out uint value);
                    if (result < 0) return result;
                    if (i.Reg0 != i.Reg1) r[i.Reg0].u32 += 2;
                    r[i.Reg1].u32 = (uint)(short)value;
                    return 0;
                }
                case 6:
                {
                    return cpu.tlb.TLB_Write(r[i.Reg1].u32 + i.Reg0 * 2, 16, r[R0].u32);
                }
                case 7:
                {
                    int result = cpu.tlb.TLB_Read(r[i.Reg1].u32 + i.Reg0 * 2, 16, out uint value);
                    if (result < 0) return result;
                    r[R0].u32 = (uint)(short)value;
                    return 0;
                }
                case 8:
                {
                    int result = cpu.tlb.TLB_Read(pcBase + i.Reg0 * 2, 16, out uint value);
                    if (result < 0) return result;
                    r[i.Reg1].u32 = (uint)(short)value;
                    return 0;
                }
                case 9:
                {
                    return cpu.tlb.TLB_Write(r[GBR].u32 + i.Reg0 * 2, 16, r[R0].u32);
                }
                case 10:
                {
                    int result = cpu.tlb.TLB_Read(r[GBR].u32 + i.Reg0 * 2, 16, out uint value);
                    if (result < 0) return result;
                    r[R0].u32 = (uint)(short)value;
                    return 0;
                }
                default: return UnknownInstruction;
            }
        }

        private static int _ASM_MOVA(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint pcBase = cpu.runState->InDelaySlot ? cpu.runState->DelayTarget + 2 : cpu.Position + 4;
            r[R0].u32 = (pcBase & ~3u) + i.Reg0 * 4;
            return 0;
        }

        private static int _ASM_MOVT(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg0].u32 = (r[SR].u32 & 1u);
            return 0;
        }

        private static int _ASM_MUL_L(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[MACL].u32 = r[i.Reg0].u32 * r[i.Reg1].u32;
            return 0;
        }

        private static int _ASM_MULS_W(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[MACL].u32 = (uint)((short)r[i.Reg0].u32 * (short)r[i.Reg1].u32);
            return 0;
        }

        private static int _ASM_MULU_W(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[MACL].u32 = (uint)(ushort)r[i.Reg0].u32 * (ushort)r[i.Reg1].u32;
            return 0;
        }

        private static int _ASM_NEG(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg1].u32 = 0u - r[i.Reg0].u32;
            return 0;
        }

        private static int _ASM_NEGC(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            ulong value = (ulong)r[i.Reg0].u32 + (r[SR].u32 & 1u);
            r[i.Reg1].u32 = 0u - (uint)value;
            r[SR].u32 = (r[SR].u32 & ~1u) | ((value != 0) ? 1u : 0u);
            return 0;
        }

        private static int _ASM_NOP(SH2 cpu, ref ISA.ICacheEntry i)
        {
            
            return 0;
        }

        private static int _ASM_NOT(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg1].u32 = ~r[i.Reg0].u32;
            return 0;
        }

        private static int _ASM_OR(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if (i.Form == 0)
                r[i.Reg1].u32 |= r[i.Reg0].u32;
            else
                r[R0].u32 |= i.Reg0;
            return 0;
        }

        private static int _ASM_OR_B(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint address = r[GBR].u32 + r[R0].u32;
            int result = cpu.tlb.TLB_Read(address, 8, out uint value);
            if (result < 0) return result;
            return cpu.tlb.TLB_Write(address, 8, value | i.Reg0);
        }

        private static int _ASM_ROTCL(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint bit = r[i.Reg0].u32 >> 31;
            r[i.Reg0].u32 = (r[i.Reg0].u32 << 1) | (r[SR].u32 & 1u);
            r[SR].u32 = (r[SR].u32 & ~1u) | bit;
            return 0;
        }

        private static int _ASM_ROTCR(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint bit = r[i.Reg0].u32 & 1;
            r[i.Reg0].u32 = (r[i.Reg0].u32 >> 1) | ((r[SR].u32 & 1u) << 31);
            r[SR].u32 = (r[SR].u32 & ~1u) | bit;
            return 0;
        }

        private static int _ASM_ROTL(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint bit = r[i.Reg0].u32 >> 31;
            r[i.Reg0].u32 = (r[i.Reg0].u32 << 1) | bit;
            r[SR].u32 = (r[SR].u32 & ~1u) | bit;
            return 0;
        }

        private static int _ASM_ROTR(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint bit = r[i.Reg0].u32 & 1;
            r[i.Reg0].u32 = (r[i.Reg0].u32 >> 1) | (bit << 31);
            r[SR].u32 = (r[SR].u32 & ~1u) | bit;
            return 0;
        }

        private static int _ASM_RTE(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if (cpu.runState->InDelaySlot) return UnknownInstruction;
            uint sp = r[R15].u32;
            int result = cpu.tlb.TLB_Read(sp, 32, out uint target);
            if (result < 0) return result;
            result = cpu.tlb.TLB_Read(sp + 4, 32, out uint sr);
            if (result < 0) return result;
            r[R15].u32 = sp + 8;
            r[SR].u32 = sr & 0x3F3u;
            cpu.runState->isBranching = 1;
            cpu.runState->DelayTarget = target;
            return 0;
        }

        private static int _ASM_RTS(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if (cpu.runState->InDelaySlot) return UnknownInstruction;
            cpu.runState->isBranching = 1;
            cpu.runState->DelayTarget = r[PR].u32;
            return 0;
        }

        private static int _ASM_SETT(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[SR].u32 |= 1u;
            return 0;
        }

        private static int _ASM_SHAL(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint bit = r[i.Reg0].u32 >> 31;
            r[i.Reg0].u32 = r[i.Reg0].u32 << 1;
            r[SR].u32 = (r[SR].u32 & ~1u) | bit;
            return 0;
        }

        private static int _ASM_SHAR(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint bit = r[i.Reg0].u32 & 1;
            r[i.Reg0].u32 = (uint)((int)r[i.Reg0].u32 >> 1);
            r[SR].u32 = (r[SR].u32 & ~1u) | bit;
            return 0;
        }

        private static int _ASM_SHLL(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint bit = r[i.Reg0].u32 >> 31;
            r[i.Reg0].u32 = r[i.Reg0].u32 << 1;
            r[SR].u32 = (r[SR].u32 & ~1u) | bit;
            return 0;
        }

        private static int _ASM_SHLL16(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg0].u32 <<= 16;
            return 0;
        }

        private static int _ASM_SHLL2(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg0].u32 <<= 2;
            return 0;
        }

        private static int _ASM_SHLL8(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg0].u32 <<= 8;
            return 0;
        }

        private static int _ASM_SHLR(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint bit = r[i.Reg0].u32 & 1;
            r[i.Reg0].u32 = r[i.Reg0].u32 >> 1;
            r[SR].u32 = (r[SR].u32 & ~1u) | bit;
            return 0;
        }

        private static int _ASM_SHLR16(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg0].u32 >>= 16;
            return 0;
        }

        private static int _ASM_SHLR2(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg0].u32 >>= 2;
            return 0;
        }

        private static int _ASM_SHLR8(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg0].u32 >>= 8;
            return 0;
        }

        private static int _ASM_SLEEP(SH2 cpu, ref ISA.ICacheEntry i)
        {
            cpu.runState->Sleeping = true;
            return 1;
        }

        private static int _ASM_STC(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            switch (i.Form)
            {
                case 0:
                {
                    r[i.Reg0].u32 = r[SR].u32;
                    return 0;
                }
                case 1:
                {
                    r[i.Reg0].u32 = r[GBR].u32;
                    return 0;
                }
                case 2:
                {
                    r[i.Reg0].u32 = r[VBR].u32;
                    return 0;
                }
                default: return UnknownInstruction;
            }
        }

        private static int _ASM_STC_L(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            switch (i.Form)
            {
                case 0:
                {
                    uint address = r[i.Reg0].u32 - 4;
                    int result = cpu.tlb.TLB_Write(address, 32, r[SR].u32);
                    if (result < 0) return result;
                    r[i.Reg0].u32 = address;
                    return result;
                }
                case 1:
                {
                    uint address = r[i.Reg0].u32 - 4;
                    int result = cpu.tlb.TLB_Write(address, 32, r[GBR].u32);
                    if (result < 0) return result;
                    r[i.Reg0].u32 = address;
                    return result;
                }
                case 2:
                {
                    uint address = r[i.Reg0].u32 - 4;
                    int result = cpu.tlb.TLB_Write(address, 32, r[VBR].u32);
                    if (result < 0) return result;
                    r[i.Reg0].u32 = address;
                    return result;
                }
                default: return UnknownInstruction;
            }
        }

        private static int _ASM_STS(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            switch (i.Form)
            {
                case 0:
                {
                    r[i.Reg0].u32 = r[MACH].u32;
                    return 0;
                }
                case 1:
                {
                    r[i.Reg0].u32 = r[MACL].u32;
                    return 0;
                }
                case 2:
                {
                    r[i.Reg0].u32 = r[PR].u32;
                    return 0;
                }
                default: return UnknownInstruction;
            }
        }

        private static int _ASM_STS_L(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            switch (i.Form)
            {
                case 0:
                {
                    uint address = r[i.Reg0].u32 - 4;
                    int result = cpu.tlb.TLB_Write(address, 32, r[MACH].u32);
                    if (result < 0) return result;
                    r[i.Reg0].u32 = address;
                    return result;
                }
                case 1:
                {
                    uint address = r[i.Reg0].u32 - 4;
                    int result = cpu.tlb.TLB_Write(address, 32, r[MACL].u32);
                    if (result < 0) return result;
                    r[i.Reg0].u32 = address;
                    return result;
                }
                case 2:
                {
                    uint address = r[i.Reg0].u32 - 4;
                    int result = cpu.tlb.TLB_Write(address, 32, r[PR].u32);
                    if (result < 0) return result;
                    r[i.Reg0].u32 = address;
                    return result;
                }
                default: return UnknownInstruction;
            }
        }

        private static int _ASM_SUB(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg1].u32 -= r[i.Reg0].u32;
            return 0;
        }

        private static int _ASM_SUBC(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            ulong value = (ulong)r[i.Reg1].u32 - r[i.Reg0].u32 - (r[SR].u32 & 1u);
            r[i.Reg1].u32 = (uint)value;
            r[SR].u32 = (r[SR].u32 & ~1u) | (((value >> 32) != 0) ? 1u : 0u);
            return 0;
        }

        private static int _ASM_SUBV(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            long value = (long)(int)r[i.Reg1].u32 - (int)r[i.Reg0].u32;
            r[i.Reg1].u32 = (uint)value;
            r[SR].u32 = (r[SR].u32 & ~1u) | ((value > int.MaxValue || value < int.MinValue) ? 1u : 0u);
            return 0;
        }

        private static int _ASM_SWAP_B(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg1].u32 = (r[i.Reg0].u32 & 0xFFFF0000u) | ((r[i.Reg0].u32 & 0xFF) << 8) | ((r[i.Reg0].u32 >> 8) & 0xFF);
            return 0;
        }

        private static int _ASM_SWAP_W(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg1].u32 = (r[i.Reg0].u32 << 16) | (r[i.Reg0].u32 >> 16);
            return 0;
        }

        private static int _ASM_TAS_B(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            int result = cpu.tlb.TLB_Read(r[i.Reg0].u32, 8, out uint value);
            if (result < 0) return result;
            result = cpu.tlb.TLB_Write(r[i.Reg0].u32, 8, value | 0x80);
            if (result < 0) return result;
            r[SR].u32 = (r[SR].u32 & ~1u) | ((value == 0) ? 1u : 0u);
            return result;
        }

        private static int _ASM_TRAPA(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if (cpu.runState->InDelaySlot) return UnknownInstruction;
            uint sp = r[R15].u32;
            int result = cpu.tlb.TLB_Read(r[VBR].u32 + i.Reg0 * 4, 32, out uint target);
            if (result < 0) return result;
            result = cpu.tlb.TLB_Write(sp - 4, 32, r[SR].u32);
            if (result < 0) return result;
            result = cpu.tlb.TLB_Write(sp - 8, 32, cpu.Position + 2);
            if (result < 0) return result;
            r[R15].u32 = sp - 8;
            cpu.runState->isBranching = 2;
            cpu.runState->DelayTarget = target;
            return 0;
        }

        private static int _ASM_TST(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[SR].u32 = (r[SR].u32 & ~1u) | ((i.Form == 0 ? (r[i.Reg1].u32 & r[i.Reg0].u32) == 0 : (r[R0].u32 & i.Reg0) == 0) ? 1u : 0u);
            return 0;
        }

        private static int _ASM_TST_B(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint address = r[GBR].u32 + r[R0].u32;
            int result = cpu.tlb.TLB_Read(address, 8, out uint value);
            if (result < 0) return result;
            r[SR].u32 = (r[SR].u32 & ~1u) | (((value & i.Reg0) == 0) ? 1u : 0u);
            return 0;
        }

        private static int _ASM_XOR(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if (i.Form == 0)
                r[i.Reg1].u32 ^= r[i.Reg0].u32;
            else
                r[R0].u32 ^= i.Reg0;
            return 0;
        }

        private static int _ASM_XOR_B(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint address = r[GBR].u32 + r[R0].u32;
            int result = cpu.tlb.TLB_Read(address, 8, out uint value);
            if (result < 0) return result;
            return cpu.tlb.TLB_Write(address, 8, value ^ i.Reg0);
        }

        private static int _ASM_XTRCT(SH2 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg1].u32 = (r[i.Reg0].u32 << 16) | (r[i.Reg1].u32 >> 16);
            return 0;
        }

    }
}
