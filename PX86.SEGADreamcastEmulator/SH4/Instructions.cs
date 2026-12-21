using ISA = PX86.SH4;

namespace PX86.SEGADreamcastEmulator.SH4
{
    public unsafe partial class SH4
    {
        private static int _ASM_ADD(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if (i.Form == 0)
                r[i.Reg1].u32 += r[i.Reg0].u32;
            else
                r[i.Reg1].u32 += unchecked((uint)(sbyte)i.Reg0);
            return 0;
        }

        private static int _ASM_ADDC(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            ulong value = (ulong)r[i.Reg1].u32 + r[i.Reg0].u32 + (r[SR].u32 & 1u);
            r[i.Reg1].u32 = (uint)value;
            r[SR].u32 = (r[SR].u32 & ~1u) | (((value >> 32) != 0) ? 1u : 0u);
            return 0;
        }

        private static int _ASM_ADDV(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            long value = (long)(int)r[i.Reg1].u32 + (int)r[i.Reg0].u32;
            r[i.Reg1].u32 = (uint)value;
            r[SR].u32 = (r[SR].u32 & ~1u) | ((value > int.MaxValue || value < int.MinValue) ? 1u : 0u);
            return 0;
        }

        private static int _ASM_AND(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if (i.Form == 0)
                r[i.Reg1].u32 &= r[i.Reg0].u32;
            else
                r[R0].u32 &= i.Reg0;
            return 0;
        }

        private static int _ASM_AND_B(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint address = r[GBR].u32 + r[R0].u32;
            int result = cpu.tlb.TLB_Read(address, 8, out uint value);
            if (result < 0) return result;
            return cpu.tlb.TLB_Write(address, 8, value & i.Reg0);
        }

        private static int _ASM_BF(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if (cpu.runState->InDelay != 0) return EXC_SLOT_ILLEGAL;
            if ((r[SR].u32 & SR_T) == 0)
            {
                cpu.runState->isBranching = BranchImmediate;
                cpu.runState->GlobalNewAddress = cpu.Position + 4 + (uint)((sbyte)i.Reg0 * 2);
            }
            return 0;
        }

        private static int _ASM_BF_S(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if (cpu.runState->InDelay != 0) return EXC_SLOT_ILLEGAL;
            // The slot executes either way; a not-taken branch falls through after it.
            cpu.runState->isBranching = BranchDelayed;
            cpu.runState->GlobalNewAddress = (r[SR].u32 & SR_T) == 0 ? cpu.Position + 4 + (uint)((sbyte)i.Reg0 * 2) : cpu.Position + 4;
            return 0;
        }

        private static int _ASM_BRA(SH4 cpu, ref ISA.ICacheEntry i)
        {
            if (cpu.runState->InDelay != 0) return EXC_SLOT_ILLEGAL;
            cpu.runState->isBranching = BranchDelayed;
            cpu.runState->GlobalNewAddress = cpu.Position + 4 + (uint)((int)(i.Reg0 << 20) >> 19);
            return 0;
        }

        private static int _ASM_BRAF(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if (cpu.runState->InDelay != 0) return EXC_SLOT_ILLEGAL;
            cpu.runState->isBranching = BranchDelayed;
            cpu.runState->GlobalNewAddress = cpu.Position + 4 + r[i.Reg0].u32;
            return 0;
        }

        private static int _ASM_BSR(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if (cpu.runState->InDelay != 0) return EXC_SLOT_ILLEGAL;
            uint pc = cpu.Position;
            r[PR].u32 = pc + 4;
            cpu.runState->isBranching = BranchDelayed;
            cpu.runState->GlobalNewAddress = pc + 4 + (uint)((int)(i.Reg0 << 20) >> 19);
            return 0;
        }

        private static int _ASM_BSRF(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if (cpu.runState->InDelay != 0) return EXC_SLOT_ILLEGAL;
            uint pc = cpu.Position;
            uint target = pc + 4 + r[i.Reg0].u32;
            r[PR].u32 = pc + 4;
            cpu.runState->isBranching = BranchDelayed;
            cpu.runState->GlobalNewAddress = target;
            return 0;
        }

        private static int _ASM_BT(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if (cpu.runState->InDelay != 0) return EXC_SLOT_ILLEGAL;
            if ((r[SR].u32 & SR_T) != 0)
            {
                cpu.runState->isBranching = BranchImmediate;
                cpu.runState->GlobalNewAddress = cpu.Position + 4 + (uint)((sbyte)i.Reg0 * 2);
            }
            return 0;
        }

        private static int _ASM_BT_S(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if (cpu.runState->InDelay != 0) return EXC_SLOT_ILLEGAL;
            cpu.runState->isBranching = BranchDelayed;
            cpu.runState->GlobalNewAddress = (r[SR].u32 & SR_T) != 0 ? cpu.Position + 4 + (uint)((sbyte)i.Reg0 * 2) : cpu.Position + 4;
            return 0;
        }

        private static int _ASM_CLRMAC(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[MACH].u32 = r[MACL].u32 = 0;
            return 0;
        }

        private static int _ASM_CLRS(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[SR].u32 &= ~2u;
            return 0;
        }

        private static int _ASM_CLRT(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[SR].u32 &= ~1u;
            return 0;
        }

        private static int _ASM_CMP_EQ(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[SR].u32 = (r[SR].u32 & ~1u) | ((i.Form == 0 ? r[i.Reg1].u32 == r[i.Reg0].u32 : r[R0].u32 == unchecked((uint)(sbyte)i.Reg0)) ? 1u : 0u);
            return 0;
        }

        private static int _ASM_CMP_GE(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[SR].u32 = (r[SR].u32 & ~1u) | (((int)r[i.Reg1].u32 >= (int)r[i.Reg0].u32) ? 1u : 0u);
            return 0;
        }

        private static int _ASM_CMP_GT(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[SR].u32 = (r[SR].u32 & ~1u) | (((int)r[i.Reg1].u32 > (int)r[i.Reg0].u32) ? 1u : 0u);
            return 0;
        }

        private static int _ASM_CMP_HI(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[SR].u32 = (r[SR].u32 & ~1u) | ((r[i.Reg1].u32 > r[i.Reg0].u32) ? 1u : 0u);
            return 0;
        }

        private static int _ASM_CMP_HS(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[SR].u32 = (r[SR].u32 & ~1u) | ((r[i.Reg1].u32 >= r[i.Reg0].u32) ? 1u : 0u);
            return 0;
        }

        private static int _ASM_CMP_PL(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[SR].u32 = (r[SR].u32 & ~1u) | (((int)r[i.Reg0].u32 > 0) ? 1u : 0u);
            return 0;
        }

        private static int _ASM_CMP_PZ(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[SR].u32 = (r[SR].u32 & ~1u) | (((int)r[i.Reg0].u32 >= 0) ? 1u : 0u);
            return 0;
        }

        private static int _ASM_CMP_STR(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint value = r[i.Reg0].u32 ^ r[i.Reg1].u32;
            r[SR].u32 = (r[SR].u32 & ~1u) | ((((value - 0x01010101u) & ~value & 0x80808080u) != 0) ? 1u : 0u);
            return 0;
        }

        private static int _ASM_DIV0S(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint q = r[i.Reg1].u32 >> 31;
            uint m = r[i.Reg0].u32 >> 31;
            r[SR].u32 = (r[SR].u32 & ~0x301u) | (q << 8) | (m << 9) | (q ^ m);
            return 0;
        }

        private static int _ASM_DIV0U(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[SR].u32 &= ~0x301u;
            return 0;
        }

        private static int _ASM_DIV1(SH4 cpu, ref ISA.ICacheEntry i)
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

        private static int _ASM_DMULS_L(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            ulong value = (ulong)((long)(int)r[i.Reg0].u32 * (int)r[i.Reg1].u32);
            r[MACL].u32 = (uint)value;
            r[MACH].u32 = (uint)(value >> 32);
            return 0;
        }

        private static int _ASM_DMULU_L(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            ulong value = (ulong)r[i.Reg0].u32 * r[i.Reg1].u32;
            r[MACL].u32 = (uint)value;
            r[MACH].u32 = (uint)(value >> 32);
            return 0;
        }

        private static int _ASM_DT(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg0].u32--;
            r[SR].u32 = (r[SR].u32 & ~1u) | ((r[i.Reg0].u32 == 0) ? 1u : 0u);
            return 0;
        }

        private static int _ASM_EXTS_B(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg1].u32 = (uint)(sbyte)r[i.Reg0].u32;
            return 0;
        }

        private static int _ASM_EXTS_W(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg1].u32 = (uint)(short)r[i.Reg0].u32;
            return 0;
        }

        private static int _ASM_EXTU_B(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg1].u32 = (byte)r[i.Reg0].u32;
            return 0;
        }

        private static int _ASM_EXTU_W(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg1].u32 = (ushort)r[i.Reg0].u32;
            return 0;
        }

        private static int _ASM_JMP(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if (cpu.runState->InDelay != 0) return EXC_SLOT_ILLEGAL;
            if (cpu.runState->FastBoot && IsSystemCall(r[i.Reg0].u32))
            {
                cpu.runState->FastBoot = false;
                return FastBootReturn;
            }
            cpu.runState->isBranching = BranchDelayed;
            cpu.runState->GlobalNewAddress = r[i.Reg0].u32;
            return 0;
        }

        private static int _ASM_JSR(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if (cpu.runState->InDelay != 0) return EXC_SLOT_ILLEGAL;
            uint target = r[i.Reg0].u32;
            if (cpu.runState->FastBoot && IsSystemCall(target))
            {
                cpu.runState->FastBoot = false;
                return FastBootReturn;
            }
            r[PR].u32 = cpu.Position + 4;
            cpu.runState->isBranching = BranchDelayed;
            cpu.runState->GlobalNewAddress = target;
            return 0;
        }

        private static int _ASM_LDC(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            // Only GBR is accessible in user mode.
            if (i.Form != 1 && (r[SR].u32 & SR_MD) == 0) return EXC_ILLEGAL;
            switch (i.Form)
            {
                case 0:
                {
                    uint value = r[i.Reg0].u32;
                    cpu.SetSR(value);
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
                case 3:
                {
                    uint value = r[i.Reg0].u32;
                    r[SSR].u32 = value;
                    return 0;
                }
                case 4:
                {
                    uint value = r[i.Reg0].u32;
                    r[SPC].u32 = value;
                    return 0;
                }
                case 5:
                {
                    uint value = r[i.Reg0].u32;
                    r[DBR].u32 = value;
                    return 0;
                }
                case 6:
                {
                    uint value = r[i.Reg0].u32;
                    r[R0_BANK + i.Reg1].u32 = value;
                    return 0;
                }
                default: return UnknownInstruction;
            }
        }

        private static int _ASM_LDC_L(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            // Only GBR is accessible in user mode.
            if (i.Form != 1 && (r[SR].u32 & SR_MD) == 0) return EXC_ILLEGAL;
            switch (i.Form)
            {
                case 0:
                {
                    int result = cpu.tlb.TLB_Read(r[i.Reg0].u32, 32, out uint value);
                    if (result < 0) return result;
                    r[i.Reg0].u32 += 4;
                    cpu.SetSR(value);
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
                case 3:
                {
                    int result = cpu.tlb.TLB_Read(r[i.Reg0].u32, 32, out uint value);
                    if (result < 0) return result;
                    r[i.Reg0].u32 += 4;
                    r[SSR].u32 = value;
                    return 0;
                }
                case 4:
                {
                    int result = cpu.tlb.TLB_Read(r[i.Reg0].u32, 32, out uint value);
                    if (result < 0) return result;
                    r[i.Reg0].u32 += 4;
                    r[SPC].u32 = value;
                    return 0;
                }
                case 5:
                {
                    int result = cpu.tlb.TLB_Read(r[i.Reg0].u32, 32, out uint value);
                    if (result < 0) return result;
                    r[i.Reg0].u32 += 4;
                    r[DBR].u32 = value;
                    return 0;
                }
                case 6:
                {
                    int result = cpu.tlb.TLB_Read(r[i.Reg0].u32, 32, out uint value);
                    if (result < 0) return result;
                    r[i.Reg0].u32 += 4;
                    r[R0_BANK + i.Reg1].u32 = value;
                    return 0;
                }
                default: return UnknownInstruction;
            }
        }

        private static int _ASM_LDS(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if (i.Form >= 3 && (r[SR].u32 & SR_FD) != 0) return EXC_FPU_DISABLE;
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
                case 3:
                {
                    uint value = r[i.Reg0].u32;
                    r[FPUL].u32 = value;
                    return 0;
                }
                case 4:
                {
                    uint value = r[i.Reg0].u32;
                    cpu.SetFPSCR(value);
                    return 0;
                }
                default: return UnknownInstruction;
            }
        }

        private static int _ASM_LDS_L(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if (i.Form >= 3 && (r[SR].u32 & SR_FD) != 0) return EXC_FPU_DISABLE;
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
                case 3:
                {
                    int result = cpu.tlb.TLB_Read(r[i.Reg0].u32, 32, out uint value);
                    if (result < 0) return result;
                    r[i.Reg0].u32 += 4;
                    r[FPUL].u32 = value;
                    return 0;
                }
                case 4:
                {
                    int result = cpu.tlb.TLB_Read(r[i.Reg0].u32, 32, out uint value);
                    if (result < 0) return result;
                    r[i.Reg0].u32 += 4;
                    cpu.SetFPSCR(value);
                    return 0;
                }
                default: return UnknownInstruction;
            }
        }

        private static int _ASM_LDTLB(SH4 cpu, ref ISA.ICacheEntry i)
        {
            if ((cpu.GPr[SR].u32 & SR_MD) == 0) return EXC_ILLEGAL;
            cpu.tlb.hw.ccn.LoadTLB();
            return 0;
        }

        private static int _ASM_MAC_L(SH4 cpu, ref ISA.ICacheEntry i)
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

        private static int _ASM_MAC_W(SH4 cpu, ref ISA.ICacheEntry i)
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

        private static int _ASM_MOV(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg1].u32 = i.Form == 0 ? r[i.Reg0].u32 : unchecked((uint)(sbyte)i.Reg0);
            return 0;
        }

        private static int _ASM_MOV_B(SH4 cpu, ref ISA.ICacheEntry i)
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
                    return 0;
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

        private static int _ASM_MOV_L(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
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
                    return 0;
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
                    int result = cpu.tlb.TLB_Read(((cpu.Position + 4) & ~3u) + i.Reg0 * 4, 32, out uint value);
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

        private static int _ASM_MOV_W(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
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
                    return 0;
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
                    int result = cpu.tlb.TLB_Read(cpu.Position + 4 + i.Reg0 * 2, 16, out uint value);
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

        private static int _ASM_MOVA(SH4 cpu, ref ISA.ICacheEntry i)
        {
            cpu.GPr[R0].u32 = ((cpu.Position + 4) & ~3u) + i.Reg0 * 4;
            return 0;
        }

        private static int _ASM_MOVCA_L(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            return cpu.tlb.TLB_Write(r[i.Reg0].u32, 32, r[R0].u32);
        }

        private static int _ASM_MOVT(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg0].u32 = (r[SR].u32 & 1u);
            return 0;
        }

        private static int _ASM_MUL_L(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[MACL].u32 = r[i.Reg0].u32 * r[i.Reg1].u32;
            return 0;
        }

        private static int _ASM_MULS_W(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[MACL].u32 = (uint)((short)r[i.Reg0].u32 * (short)r[i.Reg1].u32);
            return 0;
        }

        private static int _ASM_MULU_W(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[MACL].u32 = (uint)(ushort)r[i.Reg0].u32 * (ushort)r[i.Reg1].u32;
            return 0;
        }

        private static int _ASM_NEG(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg1].u32 = 0u - r[i.Reg0].u32;
            return 0;
        }

        private static int _ASM_NEGC(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            ulong value = (ulong)r[i.Reg0].u32 + (r[SR].u32 & 1u);
            r[i.Reg1].u32 = 0u - (uint)value;
            r[SR].u32 = (r[SR].u32 & ~1u) | ((value != 0) ? 1u : 0u);
            return 0;
        }

        private static int _ASM_NOP(SH4 cpu, ref ISA.ICacheEntry i)
        {
            
            return 0;
        }

        private static int _ASM_NOT(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg1].u32 = ~r[i.Reg0].u32;
            return 0;
        }

        private static int _ASM_OCBI(SH4 cpu, ref ISA.ICacheEntry i)
        {
            // Guest memory is coherent; no physical operand cache is modeled.
            return 0;
        }

        private static int _ASM_OCBP(SH4 cpu, ref ISA.ICacheEntry i)
        {
            // Guest memory is coherent; no physical operand cache is modeled.
            return 0;
        }

        private static int _ASM_OCBWB(SH4 cpu, ref ISA.ICacheEntry i)
        {
            // Guest memory is coherent; no physical operand cache is modeled.
            return 0;
        }

        private static int _ASM_OR(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if (i.Form == 0)
                r[i.Reg1].u32 |= r[i.Reg0].u32;
            else
                r[R0].u32 |= i.Reg0;
            return 0;
        }

        private static int _ASM_OR_B(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint address = r[GBR].u32 + r[R0].u32;
            int result = cpu.tlb.TLB_Read(address, 8, out uint value);
            if (result < 0) return result;
            return cpu.tlb.TLB_Write(address, 8, value | i.Reg0);
        }

        private static int _ASM_PREF(SH4 cpu, ref ISA.ICacheEntry i)
        {
            uint address = cpu.GPr[i.Reg0].u32;
            // Only store-queue prefetches have an architectural result; operand
            // cache prefetches move no data visible to software.
            if ((address & 0xFC000000u) != 0xE0000000u)
                return 0;
            return cpu.tlb.hw.ccn.FlushStoreQueue(address);
        }

        private static int _ASM_ROTCL(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint bit = r[i.Reg0].u32 >> 31;
            r[i.Reg0].u32 = (r[i.Reg0].u32 << 1) | (r[SR].u32 & 1u);
            r[SR].u32 = (r[SR].u32 & ~1u) | bit;
            return 0;
        }

        private static int _ASM_ROTCR(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint bit = r[i.Reg0].u32 & 1;
            r[i.Reg0].u32 = (r[i.Reg0].u32 >> 1) | ((r[SR].u32 & 1u) << 31);
            r[SR].u32 = (r[SR].u32 & ~1u) | bit;
            return 0;
        }

        private static int _ASM_ROTL(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint bit = r[i.Reg0].u32 >> 31;
            r[i.Reg0].u32 = (r[i.Reg0].u32 << 1) | bit;
            r[SR].u32 = (r[SR].u32 & ~1u) | bit;
            return 0;
        }

        private static int _ASM_ROTR(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint bit = r[i.Reg0].u32 & 1;
            r[i.Reg0].u32 = (r[i.Reg0].u32 >> 1) | (bit << 31);
            r[SR].u32 = (r[SR].u32 & ~1u) | bit;
            return 0;
        }

        private static int _ASM_RTE(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if (cpu.runState->InDelay != 0) return EXC_SLOT_ILLEGAL;
            if ((r[SR].u32 & SR_MD) == 0) return EXC_ILLEGAL;
            // SR is restored before the slot executes.
            cpu.runState->GlobalNewAddress = r[SPC].u32;
            cpu.runState->isBranching = BranchDelayed;
            cpu.SetSR(r[SSR].u32);
            return 0;
        }

        private static int _ASM_RTS(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if (cpu.runState->InDelay != 0) return EXC_SLOT_ILLEGAL;
            cpu.runState->isBranching = BranchDelayed;
            cpu.runState->GlobalNewAddress = r[PR].u32;
            return 0;
        }

        private static int _ASM_SETS(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[SR].u32 |= 2u;
            return 0;
        }

        private static int _ASM_SETT(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[SR].u32 |= 1u;
            return 0;
        }

        private static int _ASM_SHAD(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if ((int)r[i.Reg0].u32 >= 0)
                r[i.Reg1].u32 <<= (int)(r[i.Reg0].u32 & 31);
            else
            {
                int shift = (int)(0u - r[i.Reg0].u32) & 31;
                r[i.Reg1].u32 = shift == 0 ? (uint)((int)r[i.Reg1].u32 >> 31) : (uint)((int)r[i.Reg1].u32 >> shift);
            }
            return 0;
        }

        private static int _ASM_SHAL(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint bit = r[i.Reg0].u32 >> 31;
            r[i.Reg0].u32 = r[i.Reg0].u32 << 1;
            r[SR].u32 = (r[SR].u32 & ~1u) | bit;
            return 0;
        }

        private static int _ASM_SHAR(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint bit = r[i.Reg0].u32 & 1;
            r[i.Reg0].u32 = (uint)((int)r[i.Reg0].u32 >> 1);
            r[SR].u32 = (r[SR].u32 & ~1u) | bit;
            return 0;
        }

        private static int _ASM_SHLD(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if ((int)r[i.Reg0].u32 >= 0)
                r[i.Reg1].u32 <<= (int)(r[i.Reg0].u32 & 31);
            else
            {
                int shift = (int)(0u - r[i.Reg0].u32) & 31;
                r[i.Reg1].u32 = shift == 0 ? 0u : r[i.Reg1].u32 >> shift;
            }
            return 0;
        }

        private static int _ASM_SHLL(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint bit = r[i.Reg0].u32 >> 31;
            r[i.Reg0].u32 = r[i.Reg0].u32 << 1;
            r[SR].u32 = (r[SR].u32 & ~1u) | bit;
            return 0;
        }

        private static int _ASM_SHLL16(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg0].u32 <<= 16;
            return 0;
        }

        private static int _ASM_SHLL2(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg0].u32 <<= 2;
            return 0;
        }

        private static int _ASM_SHLL8(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg0].u32 <<= 8;
            return 0;
        }

        private static int _ASM_SHLR(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint bit = r[i.Reg0].u32 & 1;
            r[i.Reg0].u32 = r[i.Reg0].u32 >> 1;
            r[SR].u32 = (r[SR].u32 & ~1u) | bit;
            return 0;
        }

        private static int _ASM_SHLR16(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg0].u32 >>= 16;
            return 0;
        }

        private static int _ASM_SHLR2(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg0].u32 >>= 2;
            return 0;
        }

        private static int _ASM_SHLR8(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg0].u32 >>= 8;
            return 0;
        }

        private static int _ASM_SLEEP(SH4 cpu, ref ISA.ICacheEntry i)
        {
            if ((cpu.GPr[SR].u32 & SR_MD) == 0) return EXC_ILLEGAL;
            cpu.runState->isParked = true;
            return 0;
        }

        private static int _ASM_STC(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            // Only GBR is accessible in user mode.
            if (i.Form != 1 && (r[SR].u32 & SR_MD) == 0) return EXC_ILLEGAL;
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
                case 3:
                {
                    r[i.Reg0].u32 = r[SSR].u32;
                    return 0;
                }
                case 4:
                {
                    r[i.Reg0].u32 = r[SPC].u32;
                    return 0;
                }
                case 5:
                {
                    r[i.Reg0].u32 = r[SGR].u32;
                    return 0;
                }
                case 6:
                {
                    r[i.Reg0].u32 = r[DBR].u32;
                    return 0;
                }
                case 7:
                {
                    r[i.Reg1].u32 = r[R0_BANK + i.Reg0].u32;
                    return 0;
                }
                default: return UnknownInstruction;
            }
        }

        private static int _ASM_STC_L(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            // Only GBR is accessible in user mode.
            if (i.Form != 1 && (r[SR].u32 & SR_MD) == 0) return EXC_ILLEGAL;
            switch (i.Form)
            {
                case 0:
                {
                    uint address = r[i.Reg0].u32 - 4;
                    int result = cpu.tlb.TLB_Write(address, 32, r[SR].u32);
                    if (result < 0) return result;
                    r[i.Reg0].u32 = address;
                    return 0;
                }
                case 1:
                {
                    uint address = r[i.Reg0].u32 - 4;
                    int result = cpu.tlb.TLB_Write(address, 32, r[GBR].u32);
                    if (result < 0) return result;
                    r[i.Reg0].u32 = address;
                    return 0;
                }
                case 2:
                {
                    uint address = r[i.Reg0].u32 - 4;
                    int result = cpu.tlb.TLB_Write(address, 32, r[VBR].u32);
                    if (result < 0) return result;
                    r[i.Reg0].u32 = address;
                    return 0;
                }
                case 3:
                {
                    uint address = r[i.Reg0].u32 - 4;
                    int result = cpu.tlb.TLB_Write(address, 32, r[SSR].u32);
                    if (result < 0) return result;
                    r[i.Reg0].u32 = address;
                    return 0;
                }
                case 4:
                {
                    uint address = r[i.Reg0].u32 - 4;
                    int result = cpu.tlb.TLB_Write(address, 32, r[SPC].u32);
                    if (result < 0) return result;
                    r[i.Reg0].u32 = address;
                    return 0;
                }
                case 5:
                {
                    uint address = r[i.Reg0].u32 - 4;
                    int result = cpu.tlb.TLB_Write(address, 32, r[SGR].u32);
                    if (result < 0) return result;
                    r[i.Reg0].u32 = address;
                    return 0;
                }
                case 6:
                {
                    uint address = r[i.Reg0].u32 - 4;
                    int result = cpu.tlb.TLB_Write(address, 32, r[DBR].u32);
                    if (result < 0) return result;
                    r[i.Reg0].u32 = address;
                    return 0;
                }
                case 7:
                {
                    uint address = r[i.Reg1].u32 - 4;
                    int result = cpu.tlb.TLB_Write(address, 32, r[R0_BANK + i.Reg0].u32);
                    if (result < 0) return result;
                    r[i.Reg1].u32 = address;
                    return 0;
                }
                default: return UnknownInstruction;
            }
        }

        private static int _ASM_STS(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if (i.Form >= 3 && (r[SR].u32 & SR_FD) != 0) return EXC_FPU_DISABLE;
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
                case 3:
                {
                    r[i.Reg0].u32 = r[FPUL].u32;
                    return 0;
                }
                case 4:
                {
                    r[i.Reg0].u32 = r[FPSCR].u32;
                    return 0;
                }
                default: return UnknownInstruction;
            }
        }

        private static int _ASM_STS_L(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if (i.Form >= 3 && (r[SR].u32 & SR_FD) != 0) return EXC_FPU_DISABLE;
            switch (i.Form)
            {
                case 0:
                {
                    uint address = r[i.Reg0].u32 - 4;
                    int result = cpu.tlb.TLB_Write(address, 32, r[MACH].u32);
                    if (result < 0) return result;
                    r[i.Reg0].u32 = address;
                    return 0;
                }
                case 1:
                {
                    uint address = r[i.Reg0].u32 - 4;
                    int result = cpu.tlb.TLB_Write(address, 32, r[MACL].u32);
                    if (result < 0) return result;
                    r[i.Reg0].u32 = address;
                    return 0;
                }
                case 2:
                {
                    uint address = r[i.Reg0].u32 - 4;
                    int result = cpu.tlb.TLB_Write(address, 32, r[PR].u32);
                    if (result < 0) return result;
                    r[i.Reg0].u32 = address;
                    return 0;
                }
                case 3:
                {
                    uint address = r[i.Reg0].u32 - 4;
                    int result = cpu.tlb.TLB_Write(address, 32, r[FPUL].u32);
                    if (result < 0) return result;
                    r[i.Reg0].u32 = address;
                    return 0;
                }
                case 4:
                {
                    uint address = r[i.Reg0].u32 - 4;
                    int result = cpu.tlb.TLB_Write(address, 32, r[FPSCR].u32);
                    if (result < 0) return result;
                    r[i.Reg0].u32 = address;
                    return 0;
                }
                default: return UnknownInstruction;
            }
        }

        private static int _ASM_SUB(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg1].u32 -= r[i.Reg0].u32;
            return 0;
        }

        private static int _ASM_SUBC(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            ulong value = (ulong)r[i.Reg1].u32 - r[i.Reg0].u32 - (r[SR].u32 & 1u);
            r[i.Reg1].u32 = (uint)value;
            r[SR].u32 = (r[SR].u32 & ~1u) | (((value >> 32) != 0) ? 1u : 0u);
            return 0;
        }

        private static int _ASM_SUBV(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            long value = (long)(int)r[i.Reg1].u32 - (int)r[i.Reg0].u32;
            r[i.Reg1].u32 = (uint)value;
            r[SR].u32 = (r[SR].u32 & ~1u) | ((value > int.MaxValue || value < int.MinValue) ? 1u : 0u);
            return 0;
        }

        private static int _ASM_SWAP_B(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg1].u32 = (r[i.Reg0].u32 & 0xFFFF0000u) | ((r[i.Reg0].u32 & 0xFF) << 8) | ((r[i.Reg0].u32 >> 8) & 0xFF);
            return 0;
        }

        private static int _ASM_SWAP_W(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg1].u32 = (r[i.Reg0].u32 << 16) | (r[i.Reg0].u32 >> 16);
            return 0;
        }

        private static int _ASM_TAS_B(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            int result = cpu.tlb.TLB_Read(r[i.Reg0].u32, 8, out uint value);
            if (result < 0) return result;
            result = cpu.tlb.TLB_Write(r[i.Reg0].u32, 8, value | 0x80);
            if (result < 0) return result;
            r[SR].u32 = (r[SR].u32 & ~1u) | ((value == 0) ? 1u : 0u);
            return 0;
        }

        private static int _ASM_TRAPA(SH4 cpu, ref ISA.ICacheEntry i)
        {
            if (cpu.runState->InDelay != 0) return EXC_SLOT_ILLEGAL;
            cpu.tlb.hw.ccn.Tra = i.Reg0 << 2;
            return ExceptionCode - (int)EXPEVT_TRAPA;
        }

        private static int _ASM_TST(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[SR].u32 = (r[SR].u32 & ~1u) | ((i.Form == 0 ? (r[i.Reg1].u32 & r[i.Reg0].u32) == 0 : (r[R0].u32 & i.Reg0) == 0) ? 1u : 0u);
            return 0;
        }

        private static int _ASM_TST_B(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint address = r[GBR].u32 + r[R0].u32;
            int result = cpu.tlb.TLB_Read(address, 8, out uint value);
            if (result < 0) return result;
            r[SR].u32 = (r[SR].u32 & ~1u) | (((value & i.Reg0) == 0) ? 1u : 0u);
            return 0;
        }

        private static int _ASM_XOR(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            if (i.Form == 0)
                r[i.Reg1].u32 ^= r[i.Reg0].u32;
            else
                r[R0].u32 ^= i.Reg0;
            return 0;
        }

        private static int _ASM_XOR_B(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint address = r[GBR].u32 + r[R0].u32;
            int result = cpu.tlb.TLB_Read(address, 8, out uint value);
            if (result < 0) return result;
            return cpu.tlb.TLB_Write(address, 8, value ^ i.Reg0);
        }

        private static int _ASM_XTRCT(SH4 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[i.Reg1].u32 = (r[i.Reg0].u32 << 16) | (r[i.Reg1].u32 >> 16);
            return 0;
        }
    }
}
