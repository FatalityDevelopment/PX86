using ISA = PX86.M68000;

namespace PX86.SEGAGenesisEmulator.M68000
{
    public unsafe partial class M68000
    {
        private static int _ASM_MOVE(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int srcEA = (int)(instruction.Reg0);
            int srcMode = srcEA >> 3;
            int srcReg = srcEA & 7;
            uint srcExt = instruction.Reg1;
            uint srcAddress = 0;
            int srcStep = size == 1 && srcReg == 7 ? 2 : size;
            switch (srcMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    break;
                case 3:
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    cpu.GPr[A0 + srcReg].u32 += (uint)srcStep;
                    break;
                case 4:
                    cpu.GPr[A0 + srcReg].u32 -= (uint)srcStep;
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    break;
                case 5:
                    srcAddress = unchecked(cpu.GPr[A0 + srcReg].u32 + (uint)(short)srcExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[srcExt >> 12 & 15].u32;
                        if ((srcExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        srcAddress = unchecked(cpu.GPr[A0 + srcReg].u32 + index + (uint)(sbyte)srcExt);
                        break;
                    }
                case 7:
                    switch (srcReg)
                    {
                        case 0:
                            srcAddress = unchecked((uint)(short)srcExt);
                            break;
                        case 1:
                            srcAddress = srcExt;
                            break;
                        case 2:
                            srcAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)srcExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[srcExt >> 12 & 15].u32;
                                if ((srcExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                srcAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)srcExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint value;
            switch (srcMode)
            {
                case 0:
                    value = cpu.GPr[srcReg].u32;
                    break;
                case 1:
                    value = cpu.GPr[A0 + srcReg].u32;
                    break;
                default:
                    if (srcEA == 60)
                        value = srcExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(srcAddress, size * 8, out value);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            value &= mask;
            int dstEA = (int)(instruction.Reg2);
            dstEA = ((dstEA & 7) << 3) | (dstEA >> 3);
            int dstMode = dstEA >> 3;
            int dstReg = dstEA & 7;
            uint dstExt = instruction.Reg3;
            uint dstAddress = 0;
            int dstStep = size == 1 && dstReg == 7 ? 2 : size;
            switch (dstMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 3:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    cpu.GPr[A0 + dstReg].u32 += (uint)dstStep;
                    break;
                case 4:
                    cpu.GPr[A0 + dstReg].u32 -= (uint)dstStep;
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 5:
                    dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + (uint)(short)dstExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                        if ((dstExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + index + (uint)(sbyte)dstExt);
                        break;
                    }
                case 7:
                    switch (dstReg)
                    {
                        case 0:
                            dstAddress = unchecked((uint)(short)dstExt);
                            break;
                        case 1:
                            dstAddress = dstExt;
                            break;
                        case 2:
                            dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)dstExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                                if ((dstExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)dstExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            switch (dstMode)
            {
                case 0:
                    cpu.GPr[dstReg].u32 = (cpu.GPr[dstReg].u32 & ~mask) | (value & mask);
                    break;
                case 1:
                    cpu.GPr[A0 + dstReg].u32 = value;
                    break;
                default:
                    int writeStatus = cpu.tlb.TLB_Write(dstAddress, size * 8, value);
                    if (writeStatus < 0)
                        return writeStatus;
                    break;
            }
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C)) |
                ((value & mask) == 0 ? Z : 0) |
                ((value & sign) != 0 ? N : 0));
            return 0;
        }

        private static int _ASM_MOVEA(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int srcEA = (int)(instruction.Reg0);
            int srcMode = srcEA >> 3;
            int srcReg = srcEA & 7;
            uint srcExt = instruction.Reg1;
            uint srcAddress = 0;
            int srcStep = size == 1 && srcReg == 7 ? 2 : size;
            switch (srcMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    break;
                case 3:
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    cpu.GPr[A0 + srcReg].u32 += (uint)srcStep;
                    break;
                case 4:
                    cpu.GPr[A0 + srcReg].u32 -= (uint)srcStep;
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    break;
                case 5:
                    srcAddress = unchecked(cpu.GPr[A0 + srcReg].u32 + (uint)(short)srcExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[srcExt >> 12 & 15].u32;
                        if ((srcExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        srcAddress = unchecked(cpu.GPr[A0 + srcReg].u32 + index + (uint)(sbyte)srcExt);
                        break;
                    }
                case 7:
                    switch (srcReg)
                    {
                        case 0:
                            srcAddress = unchecked((uint)(short)srcExt);
                            break;
                        case 1:
                            srcAddress = srcExt;
                            break;
                        case 2:
                            srcAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)srcExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[srcExt >> 12 & 15].u32;
                                if ((srcExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                srcAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)srcExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint value;
            switch (srcMode)
            {
                case 0:
                    value = cpu.GPr[srcReg].u32;
                    break;
                case 1:
                    value = cpu.GPr[A0 + srcReg].u32;
                    break;
                default:
                    if (srcEA == 60)
                        value = srcExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(srcAddress, size * 8, out value);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            value &= mask;
            cpu.GPr[A0 + instruction.Reg2].u32 = size == 2 ? unchecked((uint)(short)value) : value;
            return 0;
        }

        private static int _ASM_MOVEQ(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            uint value = unchecked((uint)(sbyte)instruction.Reg1);
            cpu.GPr[instruction.Reg0].u32 = value;
            uint mask = uint.MaxValue;
            uint sign = 0x80000000;
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C)) |
                ((value & mask) == 0 ? Z : 0) |
                ((value & sign) != 0 ? N : 0));
            return 0;
        }

        private static int _ASM_LEA(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = 4;
            int srcEA = (int)(instruction.Reg0);
            int srcMode = srcEA >> 3;
            int srcReg = srcEA & 7;
            uint srcExt = instruction.Reg1;
            uint srcAddress = 0;
            int srcStep = size == 1 && srcReg == 7 ? 2 : size;
            switch (srcMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    break;
                case 3:
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    break;
                case 4:
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    break;
                case 5:
                    srcAddress = unchecked(cpu.GPr[A0 + srcReg].u32 + (uint)(short)srcExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[srcExt >> 12 & 15].u32;
                        if ((srcExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        srcAddress = unchecked(cpu.GPr[A0 + srcReg].u32 + index + (uint)(sbyte)srcExt);
                        break;
                    }
                case 7:
                    switch (srcReg)
                    {
                        case 0:
                            srcAddress = unchecked((uint)(short)srcExt);
                            break;
                        case 1:
                            srcAddress = srcExt;
                            break;
                        case 2:
                            srcAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)srcExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[srcExt >> 12 & 15].u32;
                                if ((srcExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                srcAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)srcExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            cpu.GPr[A0 + instruction.Reg2].u32 = srcAddress;
            return 0;
        }

        private static int _ASM_PEA(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = 4;
            int srcEA = (int)(instruction.Reg0);
            int srcMode = srcEA >> 3;
            int srcReg = srcEA & 7;
            uint srcExt = instruction.Reg1;
            uint srcAddress = 0;
            int srcStep = size == 1 && srcReg == 7 ? 2 : size;
            switch (srcMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    break;
                case 3:
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    break;
                case 4:
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    break;
                case 5:
                    srcAddress = unchecked(cpu.GPr[A0 + srcReg].u32 + (uint)(short)srcExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[srcExt >> 12 & 15].u32;
                        if ((srcExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        srcAddress = unchecked(cpu.GPr[A0 + srcReg].u32 + index + (uint)(sbyte)srcExt);
                        break;
                    }
                case 7:
                    switch (srcReg)
                    {
                        case 0:
                            srcAddress = unchecked((uint)(short)srcExt);
                            break;
                        case 1:
                            srcAddress = srcExt;
                            break;
                        case 2:
                            srcAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)srcExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[srcExt >> 12 & 15].u32;
                                if ((srcExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                srcAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)srcExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            cpu.GPr[A7].u32 -= 4;
            int stackStatus = cpu.tlb.TLB_Write(cpu.GPr[A7].u32, 32, srcAddress);
            if (stackStatus < 0)
                return stackStatus;
            return 0;
        }

        private static int _ASM_JMP(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = 4;
            int srcEA = (int)(instruction.Reg0);
            int srcMode = srcEA >> 3;
            int srcReg = srcEA & 7;
            uint srcExt = instruction.Reg1;
            uint srcAddress = 0;
            int srcStep = size == 1 && srcReg == 7 ? 2 : size;
            switch (srcMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    break;
                case 3:
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    break;
                case 4:
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    break;
                case 5:
                    srcAddress = unchecked(cpu.GPr[A0 + srcReg].u32 + (uint)(short)srcExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[srcExt >> 12 & 15].u32;
                        if ((srcExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        srcAddress = unchecked(cpu.GPr[A0 + srcReg].u32 + index + (uint)(sbyte)srcExt);
                        break;
                    }
                case 7:
                    switch (srcReg)
                    {
                        case 0:
                            srcAddress = unchecked((uint)(short)srcExt);
                            break;
                        case 1:
                            srcAddress = srcExt;
                            break;
                        case 2:
                            srcAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)srcExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[srcExt >> 12 & 15].u32;
                                if ((srcExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                srcAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)srcExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            cpu.runState->Address = srcAddress;
            return 0;
        }

        private static int _ASM_JSR(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = 4;
            int srcEA = (int)(instruction.Reg0);
            int srcMode = srcEA >> 3;
            int srcReg = srcEA & 7;
            uint srcExt = instruction.Reg1;
            uint srcAddress = 0;
            int srcStep = size == 1 && srcReg == 7 ? 2 : size;
            switch (srcMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    break;
                case 3:
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    break;
                case 4:
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    break;
                case 5:
                    srcAddress = unchecked(cpu.GPr[A0 + srcReg].u32 + (uint)(short)srcExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[srcExt >> 12 & 15].u32;
                        if ((srcExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        srcAddress = unchecked(cpu.GPr[A0 + srcReg].u32 + index + (uint)(sbyte)srcExt);
                        break;
                    }
                case 7:
                    switch (srcReg)
                    {
                        case 0:
                            srcAddress = unchecked((uint)(short)srcExt);
                            break;
                        case 1:
                            srcAddress = srcExt;
                            break;
                        case 2:
                            srcAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)srcExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[srcExt >> 12 & 15].u32;
                                if ((srcExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                srcAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)srcExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            cpu.GPr[A7].u32 -= 4;
            int stackStatus = cpu.tlb.TLB_Write(cpu.GPr[A7].u32, 32, cpu.runState->Address);
            if (stackStatus < 0)
                return stackStatus;
            cpu.runState->Address = srcAddress;
            return 0;
        }

        private static int _ASM_BRA(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int displacement = instruction.Form == 1 ? (sbyte)instruction.Reg1 : (short)instruction.Reg1;
            uint target = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)displacement);
            cpu.runState->Address = target;
            return 0;
        }

        private static int _ASM_BSR(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int displacement = instruction.Form == 1 ? (sbyte)instruction.Reg1 : (short)instruction.Reg1;
            uint target = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)displacement);
            cpu.GPr[A7].u32 -= 4;
            int stackStatus = cpu.tlb.TLB_Write(cpu.GPr[A7].u32, 32, cpu.runState->Address);
            if (stackStatus < 0)
                return stackStatus;
            cpu.runState->Address = target;
            return 0;
        }

        private static int _ASM_BCC(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int displacement = instruction.Form == 1 ? (sbyte)instruction.Reg1 : (short)instruction.Reg1;
            uint target = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)displacement);
            ushort sr = *cpu.SR;
            bool condition = instruction.Reg0 switch
            {
                0 => true,
                1 => false,
                2 => (sr & (C | Z)) == 0,
                3 => (sr & (C | Z)) != 0,
                4 => (sr & C) == 0,
                5 => (sr & C) != 0,
                6 => (sr & Z) == 0,
                7 => (sr & Z) != 0,
                8 => (sr & V) == 0,
                9 => (sr & V) != 0,
                10 => (sr & N) == 0,
                11 => (sr & N) != 0,
                12 => ((sr & N) != 0) == ((sr & V) != 0),
                13 => ((sr & N) != 0) != ((sr & V) != 0),
                14 => (sr & Z) == 0 && (((sr & N) != 0) == ((sr & V) != 0)),
                15 => (sr & Z) != 0 || (((sr & N) != 0) != ((sr & V) != 0)),
                _ => false
            };
            if (condition)
                cpu.runState->Address = target;
            else
                cpu.Cycles += instruction.Form == 1 ? -2 : 2;
            return 0;
        }

        private static int _ASM_DBCC(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            ushort sr = *cpu.SR;
            bool condition = instruction.Reg0 switch
            {
                0 => true,
                1 => false,
                2 => (sr & (C | Z)) == 0,
                3 => (sr & (C | Z)) != 0,
                4 => (sr & C) == 0,
                5 => (sr & C) != 0,
                6 => (sr & Z) == 0,
                7 => (sr & Z) != 0,
                8 => (sr & V) == 0,
                9 => (sr & V) != 0,
                10 => (sr & N) == 0,
                11 => (sr & N) != 0,
                12 => ((sr & N) != 0) == ((sr & V) != 0),
                13 => ((sr & N) != 0) != ((sr & V) != 0),
                14 => (sr & Z) == 0 && (((sr & N) != 0) == ((sr & V) != 0)),
                15 => (sr & Z) != 0 || (((sr & N) != 0) != ((sr & V) != 0)),
                _ => false
            };
            if (!condition)
            {
                ushort counter = --cpu.GPr[instruction.Reg1].u16;
                if (counter != 0xFFFF)
                    cpu.runState->Address = unchecked(cpu.runState->Address - 2u + (uint)(short)instruction.Reg2);
                else
                    cpu.Cycles += 4;
            }
            else
                cpu.Cycles += 2;
            return 0;
        }

        private static int _ASM_SCC(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            ushort sr = *cpu.SR;
            bool condition = instruction.Reg2 switch
            {
                0 => true,
                1 => false,
                2 => (sr & (C | Z)) == 0,
                3 => (sr & (C | Z)) != 0,
                4 => (sr & C) == 0,
                5 => (sr & C) != 0,
                6 => (sr & Z) == 0,
                7 => (sr & Z) != 0,
                8 => (sr & V) == 0,
                9 => (sr & V) != 0,
                10 => (sr & N) == 0,
                11 => (sr & N) != 0,
                12 => ((sr & N) != 0) == ((sr & V) != 0),
                13 => ((sr & N) != 0) != ((sr & V) != 0),
                14 => (sr & Z) == 0 && (((sr & N) != 0) == ((sr & V) != 0)),
                15 => (sr & Z) != 0 || (((sr & N) != 0) != ((sr & V) != 0)),
                _ => false
            };
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int dstEA = (int)(instruction.Reg0);
            int dstMode = dstEA >> 3;
            int dstReg = dstEA & 7;
            uint dstExt = instruction.Reg1;
            uint dstAddress = 0;
            int dstStep = size == 1 && dstReg == 7 ? 2 : size;
            switch (dstMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 3:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    cpu.GPr[A0 + dstReg].u32 += (uint)dstStep;
                    break;
                case 4:
                    cpu.GPr[A0 + dstReg].u32 -= (uint)dstStep;
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 5:
                    dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + (uint)(short)dstExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                        if ((dstExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + index + (uint)(sbyte)dstExt);
                        break;
                    }
                case 7:
                    switch (dstReg)
                    {
                        case 0:
                            dstAddress = unchecked((uint)(short)dstExt);
                            break;
                        case 1:
                            dstAddress = dstExt;
                            break;
                        case 2:
                            dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)dstExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                                if ((dstExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)dstExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint value = condition ? 255u : 0u;
            if (condition && dstMode == 0)
                cpu.Cycles += 2;
            switch (dstMode)
            {
                case 0:
                    cpu.GPr[dstReg].u32 = (cpu.GPr[dstReg].u32 & ~mask) | (value & mask);
                    break;
                case 1:
                    cpu.GPr[A0 + dstReg].u32 = value;
                    break;
                default:
                    int writeStatus = cpu.tlb.TLB_Write(dstAddress, size * 8, value);
                    if (writeStatus < 0)
                        return writeStatus;
                    break;
            }
            return 0;
        }

        private static int _ASM_CLR(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int dstEA = (int)(instruction.Reg0);
            int dstMode = dstEA >> 3;
            int dstReg = dstEA & 7;
            uint dstExt = instruction.Reg1;
            uint dstAddress = 0;
            int dstStep = size == 1 && dstReg == 7 ? 2 : size;
            switch (dstMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 3:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    cpu.GPr[A0 + dstReg].u32 += (uint)dstStep;
                    break;
                case 4:
                    cpu.GPr[A0 + dstReg].u32 -= (uint)dstStep;
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 5:
                    dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + (uint)(short)dstExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                        if ((dstExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + index + (uint)(sbyte)dstExt);
                        break;
                    }
                case 7:
                    switch (dstReg)
                    {
                        case 0:
                            dstAddress = unchecked((uint)(short)dstExt);
                            break;
                        case 1:
                            dstAddress = dstExt;
                            break;
                        case 2:
                            dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)dstExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                                if ((dstExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)dstExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint value = 0;
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C)) |
                ((value & mask) == 0 ? Z : 0) |
                ((value & sign) != 0 ? N : 0));
            switch (dstMode)
            {
                case 0:
                    cpu.GPr[dstReg].u32 = (cpu.GPr[dstReg].u32 & ~mask) | (value & mask);
                    break;
                case 1:
                    cpu.GPr[A0 + dstReg].u32 = value;
                    break;
                default:
                    int writeStatus = cpu.tlb.TLB_Write(dstAddress, size * 8, value);
                    if (writeStatus < 0)
                        return writeStatus;
                    break;
            }
            return 0;
        }

        private static int _ASM_TST(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int dstEA = (int)(instruction.Reg0);
            int dstMode = dstEA >> 3;
            int dstReg = dstEA & 7;
            uint dstExt = instruction.Reg1;
            uint dstAddress = 0;
            int dstStep = size == 1 && dstReg == 7 ? 2 : size;
            switch (dstMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 3:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    cpu.GPr[A0 + dstReg].u32 += (uint)dstStep;
                    break;
                case 4:
                    cpu.GPr[A0 + dstReg].u32 -= (uint)dstStep;
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 5:
                    dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + (uint)(short)dstExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                        if ((dstExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + index + (uint)(sbyte)dstExt);
                        break;
                    }
                case 7:
                    switch (dstReg)
                    {
                        case 0:
                            dstAddress = unchecked((uint)(short)dstExt);
                            break;
                        case 1:
                            dstAddress = dstExt;
                            break;
                        case 2:
                            dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)dstExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                                if ((dstExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)dstExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint old;
            switch (dstMode)
            {
                case 0:
                    old = cpu.GPr[dstReg].u32;
                    break;
                case 1:
                    old = cpu.GPr[A0 + dstReg].u32;
                    break;
                default:
                    if (dstEA == 60)
                        old = dstExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(dstAddress, size * 8, out old);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            old &= mask;
            uint value = old;
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C)) |
                ((value & mask) == 0 ? Z : 0) |
                ((value & sign) != 0 ? N : 0));
            return 0;
        }

        private static int _ASM_NOT(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int dstEA = (int)(instruction.Reg0);
            int dstMode = dstEA >> 3;
            int dstReg = dstEA & 7;
            uint dstExt = instruction.Reg1;
            uint dstAddress = 0;
            int dstStep = size == 1 && dstReg == 7 ? 2 : size;
            switch (dstMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 3:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    cpu.GPr[A0 + dstReg].u32 += (uint)dstStep;
                    break;
                case 4:
                    cpu.GPr[A0 + dstReg].u32 -= (uint)dstStep;
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 5:
                    dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + (uint)(short)dstExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                        if ((dstExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + index + (uint)(sbyte)dstExt);
                        break;
                    }
                case 7:
                    switch (dstReg)
                    {
                        case 0:
                            dstAddress = unchecked((uint)(short)dstExt);
                            break;
                        case 1:
                            dstAddress = dstExt;
                            break;
                        case 2:
                            dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)dstExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                                if ((dstExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)dstExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint old;
            switch (dstMode)
            {
                case 0:
                    old = cpu.GPr[dstReg].u32;
                    break;
                case 1:
                    old = cpu.GPr[A0 + dstReg].u32;
                    break;
                default:
                    if (dstEA == 60)
                        old = dstExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(dstAddress, size * 8, out old);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            old &= mask;
            uint value = ~old & mask;
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C)) |
                ((value & mask) == 0 ? Z : 0) |
                ((value & sign) != 0 ? N : 0));
            switch (dstMode)
            {
                case 0:
                    cpu.GPr[dstReg].u32 = (cpu.GPr[dstReg].u32 & ~mask) | (value & mask);
                    break;
                case 1:
                    cpu.GPr[A0 + dstReg].u32 = value;
                    break;
                default:
                    int writeStatus = cpu.tlb.TLB_Write(dstAddress, size * 8, value);
                    if (writeStatus < 0)
                        return writeStatus;
                    break;
            }
            return 0;
        }

        private static int _ASM_NEG(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int dstEA = (int)(instruction.Reg0);
            int dstMode = dstEA >> 3;
            int dstReg = dstEA & 7;
            uint dstExt = instruction.Reg1;
            uint dstAddress = 0;
            int dstStep = size == 1 && dstReg == 7 ? 2 : size;
            switch (dstMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 3:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    cpu.GPr[A0 + dstReg].u32 += (uint)dstStep;
                    break;
                case 4:
                    cpu.GPr[A0 + dstReg].u32 -= (uint)dstStep;
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 5:
                    dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + (uint)(short)dstExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                        if ((dstExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + index + (uint)(sbyte)dstExt);
                        break;
                    }
                case 7:
                    switch (dstReg)
                    {
                        case 0:
                            dstAddress = unchecked((uint)(short)dstExt);
                            break;
                        case 1:
                            dstAddress = dstExt;
                            break;
                        case 2:
                            dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)dstExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                                if ((dstExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)dstExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint old;
            switch (dstMode)
            {
                case 0:
                    old = cpu.GPr[dstReg].u32;
                    break;
                case 1:
                    old = cpu.GPr[A0 + dstReg].u32;
                    break;
                default:
                    if (dstEA == 60)
                        old = dstExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(dstAddress, size * 8, out old);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            old &= mask;
            uint value = unchecked(0u - old) & mask;
            bool carryOut = (ulong)0u < (ulong)old + 0u;
            bool overflow = ((0u ^ old) & (0u ^ value) & sign) != 0;
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C | X)) |
                (((value & mask) == 0) ? Z : 0) |
                ((value & sign) != 0 ? N : 0) |
                (overflow ? V : 0) |
                (carryOut ? (C | X) : 0));
            switch (dstMode)
            {
                case 0:
                    cpu.GPr[dstReg].u32 = (cpu.GPr[dstReg].u32 & ~mask) | (value & mask);
                    break;
                case 1:
                    cpu.GPr[A0 + dstReg].u32 = value;
                    break;
                default:
                    int writeStatus = cpu.tlb.TLB_Write(dstAddress, size * 8, value);
                    if (writeStatus < 0)
                        return writeStatus;
                    break;
            }
            return 0;
        }

        private static int _ASM_NEGX(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int dstEA = (int)(instruction.Reg0);
            int dstMode = dstEA >> 3;
            int dstReg = dstEA & 7;
            uint dstExt = instruction.Reg1;
            uint dstAddress = 0;
            int dstStep = size == 1 && dstReg == 7 ? 2 : size;
            switch (dstMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 3:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    cpu.GPr[A0 + dstReg].u32 += (uint)dstStep;
                    break;
                case 4:
                    cpu.GPr[A0 + dstReg].u32 -= (uint)dstStep;
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 5:
                    dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + (uint)(short)dstExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                        if ((dstExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + index + (uint)(sbyte)dstExt);
                        break;
                    }
                case 7:
                    switch (dstReg)
                    {
                        case 0:
                            dstAddress = unchecked((uint)(short)dstExt);
                            break;
                        case 1:
                            dstAddress = dstExt;
                            break;
                        case 2:
                            dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)dstExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                                if ((dstExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)dstExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint old;
            switch (dstMode)
            {
                case 0:
                    old = cpu.GPr[dstReg].u32;
                    break;
                case 1:
                    old = cpu.GPr[A0 + dstReg].u32;
                    break;
                default:
                    if (dstEA == 60)
                        old = dstExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(dstAddress, size * 8, out old);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            old &= mask;
            uint extend = (*cpu.SR & X) != 0 ? 1u : 0u;
            uint value = unchecked(0u - old - extend) & mask;
            bool carryOut = (ulong)0u < (ulong)old + extend;
            bool overflow = ((0u ^ old) & (0u ^ value) & sign) != 0;
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C | X)) |
                (((value & mask) == 0 && (*cpu.SR & Z) != 0) ? Z : 0) |
                ((value & sign) != 0 ? N : 0) |
                (overflow ? V : 0) |
                (carryOut ? (C | X) : 0));
            switch (dstMode)
            {
                case 0:
                    cpu.GPr[dstReg].u32 = (cpu.GPr[dstReg].u32 & ~mask) | (value & mask);
                    break;
                case 1:
                    cpu.GPr[A0 + dstReg].u32 = value;
                    break;
                default:
                    int writeStatus = cpu.tlb.TLB_Write(dstAddress, size * 8, value);
                    if (writeStatus < 0)
                        return writeStatus;
                    break;
            }
            return 0;
        }

        private static int _ASM_TAS(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int dstEA = (int)(instruction.Reg0);
            int dstMode = dstEA >> 3;
            int dstReg = dstEA & 7;
            uint dstExt = instruction.Reg1;
            uint dstAddress = 0;
            int dstStep = size == 1 && dstReg == 7 ? 2 : size;
            switch (dstMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 3:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    cpu.GPr[A0 + dstReg].u32 += (uint)dstStep;
                    break;
                case 4:
                    cpu.GPr[A0 + dstReg].u32 -= (uint)dstStep;
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 5:
                    dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + (uint)(short)dstExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                        if ((dstExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + index + (uint)(sbyte)dstExt);
                        break;
                    }
                case 7:
                    switch (dstReg)
                    {
                        case 0:
                            dstAddress = unchecked((uint)(short)dstExt);
                            break;
                        case 1:
                            dstAddress = dstExt;
                            break;
                        case 2:
                            dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)dstExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                                if ((dstExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)dstExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint old;
            switch (dstMode)
            {
                case 0:
                    old = cpu.GPr[dstReg].u32;
                    break;
                case 1:
                    old = cpu.GPr[A0 + dstReg].u32;
                    break;
                default:
                    if (dstEA == 60)
                        old = dstExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(dstAddress, size * 8, out old);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            old &= mask;
            uint value = old;
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C)) |
                ((value & mask) == 0 ? Z : 0) |
                ((value & sign) != 0 ? N : 0));
            value |= 0x80;
            switch (dstMode)
            {
                case 0:
                    cpu.GPr[dstReg].u32 = (cpu.GPr[dstReg].u32 & ~mask) | (value & mask);
                    break;
                case 1:
                    cpu.GPr[A0 + dstReg].u32 = value;
                    break;
                default:
                    int writeStatus = cpu.tlb.TLB_Write(dstAddress, size * 8, value);
                    if (writeStatus < 0)
                        return writeStatus;
                    break;
            }
            return 0;
        }

        private static int _ASM_ADD(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int eaEA = (int)(instruction.Reg0);
            int eaMode = eaEA >> 3;
            int eaReg = eaEA & 7;
            uint eaExt = instruction.Reg1;
            uint eaAddress = 0;
            int eaStep = size == 1 && eaReg == 7 ? 2 : size;
            switch (eaMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    eaAddress = cpu.GPr[A0 + eaReg].u32;
                    break;
                case 3:
                    eaAddress = cpu.GPr[A0 + eaReg].u32;
                    cpu.GPr[A0 + eaReg].u32 += (uint)eaStep;
                    break;
                case 4:
                    cpu.GPr[A0 + eaReg].u32 -= (uint)eaStep;
                    eaAddress = cpu.GPr[A0 + eaReg].u32;
                    break;
                case 5:
                    eaAddress = unchecked(cpu.GPr[A0 + eaReg].u32 + (uint)(short)eaExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[eaExt >> 12 & 15].u32;
                        if ((eaExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        eaAddress = unchecked(cpu.GPr[A0 + eaReg].u32 + index + (uint)(sbyte)eaExt);
                        break;
                    }
                case 7:
                    switch (eaReg)
                    {
                        case 0:
                            eaAddress = unchecked((uint)(short)eaExt);
                            break;
                        case 1:
                            eaAddress = eaExt;
                            break;
                        case 2:
                            eaAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)eaExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[eaExt >> 12 & 15].u32;
                                if ((eaExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                eaAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)eaExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint operand;
            switch (eaMode)
            {
                case 0:
                    operand = cpu.GPr[eaReg].u32;
                    break;
                case 1:
                    operand = cpu.GPr[A0 + eaReg].u32;
                    break;
                default:
                    if (eaEA == 60)
                        operand = eaExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(eaAddress, size * 8, out operand);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            operand &= mask;
            bool toMemory = (instruction.Form & 8) != 0;
            uint register = instruction.Reg2;
            uint a = toMemory ? operand : cpu.GPr[register].u32 & mask;
            uint b = toMemory ? cpu.GPr[register].u32 & mask : operand;
            uint value = unchecked(a + b) & mask;
            bool carryOut = (ulong)a + b + 0u > mask;
            bool overflow = (~(a ^ b) & (a ^ value) & sign) != 0;
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C | X)) |
                (((value & mask) == 0) ? Z : 0) |
                ((value & sign) != 0 ? N : 0) |
                (overflow ? V : 0) |
                (carryOut ? (C | X) : 0));
            if (toMemory)
            {
                switch (eaMode)
                {
                    case 0:
                        cpu.GPr[eaReg].u32 = (cpu.GPr[eaReg].u32 & ~mask) | (value & mask);
                        break;
                    case 1:
                        cpu.GPr[A0 + eaReg].u32 = value;
                        break;
                    default:
                        int writeStatus = cpu.tlb.TLB_Write(eaAddress, size * 8, value);
                        if (writeStatus < 0)
                            return writeStatus;
                        break;
                }
            }
            else
                cpu.GPr[register].u32 = (cpu.GPr[register].u32 & ~mask) | value;
            return 0;
        }

        private static int _ASM_SUB(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int eaEA = (int)(instruction.Reg0);
            int eaMode = eaEA >> 3;
            int eaReg = eaEA & 7;
            uint eaExt = instruction.Reg1;
            uint eaAddress = 0;
            int eaStep = size == 1 && eaReg == 7 ? 2 : size;
            switch (eaMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    eaAddress = cpu.GPr[A0 + eaReg].u32;
                    break;
                case 3:
                    eaAddress = cpu.GPr[A0 + eaReg].u32;
                    cpu.GPr[A0 + eaReg].u32 += (uint)eaStep;
                    break;
                case 4:
                    cpu.GPr[A0 + eaReg].u32 -= (uint)eaStep;
                    eaAddress = cpu.GPr[A0 + eaReg].u32;
                    break;
                case 5:
                    eaAddress = unchecked(cpu.GPr[A0 + eaReg].u32 + (uint)(short)eaExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[eaExt >> 12 & 15].u32;
                        if ((eaExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        eaAddress = unchecked(cpu.GPr[A0 + eaReg].u32 + index + (uint)(sbyte)eaExt);
                        break;
                    }
                case 7:
                    switch (eaReg)
                    {
                        case 0:
                            eaAddress = unchecked((uint)(short)eaExt);
                            break;
                        case 1:
                            eaAddress = eaExt;
                            break;
                        case 2:
                            eaAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)eaExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[eaExt >> 12 & 15].u32;
                                if ((eaExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                eaAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)eaExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint operand;
            switch (eaMode)
            {
                case 0:
                    operand = cpu.GPr[eaReg].u32;
                    break;
                case 1:
                    operand = cpu.GPr[A0 + eaReg].u32;
                    break;
                default:
                    if (eaEA == 60)
                        operand = eaExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(eaAddress, size * 8, out operand);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            operand &= mask;
            bool toMemory = (instruction.Form & 8) != 0;
            uint register = instruction.Reg2;
            uint a = toMemory ? operand : cpu.GPr[register].u32 & mask;
            uint b = toMemory ? cpu.GPr[register].u32 & mask : operand;
            uint value = unchecked(a - b) & mask;
            bool carryOut = (ulong)a < (ulong)b + 0u;
            bool overflow = ((a ^ b) & (a ^ value) & sign) != 0;
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C | X)) |
                (((value & mask) == 0) ? Z : 0) |
                ((value & sign) != 0 ? N : 0) |
                (overflow ? V : 0) |
                (carryOut ? (C | X) : 0));
            if (toMemory)
            {
                switch (eaMode)
                {
                    case 0:
                        cpu.GPr[eaReg].u32 = (cpu.GPr[eaReg].u32 & ~mask) | (value & mask);
                        break;
                    case 1:
                        cpu.GPr[A0 + eaReg].u32 = value;
                        break;
                    default:
                        int writeStatus = cpu.tlb.TLB_Write(eaAddress, size * 8, value);
                        if (writeStatus < 0)
                            return writeStatus;
                        break;
                }
            }
            else
                cpu.GPr[register].u32 = (cpu.GPr[register].u32 & ~mask) | value;
            return 0;
        }

        private static int _ASM_AND(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int eaEA = (int)(instruction.Reg0);
            int eaMode = eaEA >> 3;
            int eaReg = eaEA & 7;
            uint eaExt = instruction.Reg1;
            uint eaAddress = 0;
            int eaStep = size == 1 && eaReg == 7 ? 2 : size;
            switch (eaMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    eaAddress = cpu.GPr[A0 + eaReg].u32;
                    break;
                case 3:
                    eaAddress = cpu.GPr[A0 + eaReg].u32;
                    cpu.GPr[A0 + eaReg].u32 += (uint)eaStep;
                    break;
                case 4:
                    cpu.GPr[A0 + eaReg].u32 -= (uint)eaStep;
                    eaAddress = cpu.GPr[A0 + eaReg].u32;
                    break;
                case 5:
                    eaAddress = unchecked(cpu.GPr[A0 + eaReg].u32 + (uint)(short)eaExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[eaExt >> 12 & 15].u32;
                        if ((eaExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        eaAddress = unchecked(cpu.GPr[A0 + eaReg].u32 + index + (uint)(sbyte)eaExt);
                        break;
                    }
                case 7:
                    switch (eaReg)
                    {
                        case 0:
                            eaAddress = unchecked((uint)(short)eaExt);
                            break;
                        case 1:
                            eaAddress = eaExt;
                            break;
                        case 2:
                            eaAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)eaExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[eaExt >> 12 & 15].u32;
                                if ((eaExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                eaAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)eaExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint operand;
            switch (eaMode)
            {
                case 0:
                    operand = cpu.GPr[eaReg].u32;
                    break;
                case 1:
                    operand = cpu.GPr[A0 + eaReg].u32;
                    break;
                default:
                    if (eaEA == 60)
                        operand = eaExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(eaAddress, size * 8, out operand);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            operand &= mask;
            bool toMemory = (instruction.Form & 8) != 0;
            uint register = instruction.Reg2;
            uint a = toMemory ? operand : cpu.GPr[register].u32 & mask;
            uint b = toMemory ? cpu.GPr[register].u32 & mask : operand;
            uint value = unchecked(a & b) & mask;
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C)) |
                ((value & mask) == 0 ? Z : 0) |
                ((value & sign) != 0 ? N : 0));
            if (toMemory)
            {
                switch (eaMode)
                {
                    case 0:
                        cpu.GPr[eaReg].u32 = (cpu.GPr[eaReg].u32 & ~mask) | (value & mask);
                        break;
                    case 1:
                        cpu.GPr[A0 + eaReg].u32 = value;
                        break;
                    default:
                        int writeStatus = cpu.tlb.TLB_Write(eaAddress, size * 8, value);
                        if (writeStatus < 0)
                            return writeStatus;
                        break;
                }
            }
            else
                cpu.GPr[register].u32 = (cpu.GPr[register].u32 & ~mask) | value;
            return 0;
        }

        private static int _ASM_OR(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int eaEA = (int)(instruction.Reg0);
            int eaMode = eaEA >> 3;
            int eaReg = eaEA & 7;
            uint eaExt = instruction.Reg1;
            uint eaAddress = 0;
            int eaStep = size == 1 && eaReg == 7 ? 2 : size;
            switch (eaMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    eaAddress = cpu.GPr[A0 + eaReg].u32;
                    break;
                case 3:
                    eaAddress = cpu.GPr[A0 + eaReg].u32;
                    cpu.GPr[A0 + eaReg].u32 += (uint)eaStep;
                    break;
                case 4:
                    cpu.GPr[A0 + eaReg].u32 -= (uint)eaStep;
                    eaAddress = cpu.GPr[A0 + eaReg].u32;
                    break;
                case 5:
                    eaAddress = unchecked(cpu.GPr[A0 + eaReg].u32 + (uint)(short)eaExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[eaExt >> 12 & 15].u32;
                        if ((eaExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        eaAddress = unchecked(cpu.GPr[A0 + eaReg].u32 + index + (uint)(sbyte)eaExt);
                        break;
                    }
                case 7:
                    switch (eaReg)
                    {
                        case 0:
                            eaAddress = unchecked((uint)(short)eaExt);
                            break;
                        case 1:
                            eaAddress = eaExt;
                            break;
                        case 2:
                            eaAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)eaExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[eaExt >> 12 & 15].u32;
                                if ((eaExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                eaAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)eaExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint operand;
            switch (eaMode)
            {
                case 0:
                    operand = cpu.GPr[eaReg].u32;
                    break;
                case 1:
                    operand = cpu.GPr[A0 + eaReg].u32;
                    break;
                default:
                    if (eaEA == 60)
                        operand = eaExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(eaAddress, size * 8, out operand);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            operand &= mask;
            bool toMemory = (instruction.Form & 8) != 0;
            uint register = instruction.Reg2;
            uint a = toMemory ? operand : cpu.GPr[register].u32 & mask;
            uint b = toMemory ? cpu.GPr[register].u32 & mask : operand;
            uint value = unchecked(a | b) & mask;
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C)) |
                ((value & mask) == 0 ? Z : 0) |
                ((value & sign) != 0 ? N : 0));
            if (toMemory)
            {
                switch (eaMode)
                {
                    case 0:
                        cpu.GPr[eaReg].u32 = (cpu.GPr[eaReg].u32 & ~mask) | (value & mask);
                        break;
                    case 1:
                        cpu.GPr[A0 + eaReg].u32 = value;
                        break;
                    default:
                        int writeStatus = cpu.tlb.TLB_Write(eaAddress, size * 8, value);
                        if (writeStatus < 0)
                            return writeStatus;
                        break;
                }
            }
            else
                cpu.GPr[register].u32 = (cpu.GPr[register].u32 & ~mask) | value;
            return 0;
        }

        private static int _ASM_EOR(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int eaEA = (int)(instruction.Reg0);
            int eaMode = eaEA >> 3;
            int eaReg = eaEA & 7;
            uint eaExt = instruction.Reg1;
            uint eaAddress = 0;
            int eaStep = size == 1 && eaReg == 7 ? 2 : size;
            switch (eaMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    eaAddress = cpu.GPr[A0 + eaReg].u32;
                    break;
                case 3:
                    eaAddress = cpu.GPr[A0 + eaReg].u32;
                    cpu.GPr[A0 + eaReg].u32 += (uint)eaStep;
                    break;
                case 4:
                    cpu.GPr[A0 + eaReg].u32 -= (uint)eaStep;
                    eaAddress = cpu.GPr[A0 + eaReg].u32;
                    break;
                case 5:
                    eaAddress = unchecked(cpu.GPr[A0 + eaReg].u32 + (uint)(short)eaExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[eaExt >> 12 & 15].u32;
                        if ((eaExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        eaAddress = unchecked(cpu.GPr[A0 + eaReg].u32 + index + (uint)(sbyte)eaExt);
                        break;
                    }
                case 7:
                    switch (eaReg)
                    {
                        case 0:
                            eaAddress = unchecked((uint)(short)eaExt);
                            break;
                        case 1:
                            eaAddress = eaExt;
                            break;
                        case 2:
                            eaAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)eaExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[eaExt >> 12 & 15].u32;
                                if ((eaExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                eaAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)eaExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint operand;
            switch (eaMode)
            {
                case 0:
                    operand = cpu.GPr[eaReg].u32;
                    break;
                case 1:
                    operand = cpu.GPr[A0 + eaReg].u32;
                    break;
                default:
                    if (eaEA == 60)
                        operand = eaExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(eaAddress, size * 8, out operand);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            operand &= mask;
            bool toMemory = (instruction.Form & 8) != 0;
            uint register = instruction.Reg2;
            uint a = toMemory ? operand : cpu.GPr[register].u32 & mask;
            uint b = toMemory ? cpu.GPr[register].u32 & mask : operand;
            uint value = unchecked(a ^ b) & mask;
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C)) |
                ((value & mask) == 0 ? Z : 0) |
                ((value & sign) != 0 ? N : 0));
            if (toMemory)
            {
                switch (eaMode)
                {
                    case 0:
                        cpu.GPr[eaReg].u32 = (cpu.GPr[eaReg].u32 & ~mask) | (value & mask);
                        break;
                    case 1:
                        cpu.GPr[A0 + eaReg].u32 = value;
                        break;
                    default:
                        int writeStatus = cpu.tlb.TLB_Write(eaAddress, size * 8, value);
                        if (writeStatus < 0)
                            return writeStatus;
                        break;
                }
            }
            else
                cpu.GPr[register].u32 = (cpu.GPr[register].u32 & ~mask) | value;
            return 0;
        }

        private static int _ASM_CMP(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int eaEA = (int)(instruction.Reg0);
            int eaMode = eaEA >> 3;
            int eaReg = eaEA & 7;
            uint eaExt = instruction.Reg1;
            uint eaAddress = 0;
            int eaStep = size == 1 && eaReg == 7 ? 2 : size;
            switch (eaMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    eaAddress = cpu.GPr[A0 + eaReg].u32;
                    break;
                case 3:
                    eaAddress = cpu.GPr[A0 + eaReg].u32;
                    cpu.GPr[A0 + eaReg].u32 += (uint)eaStep;
                    break;
                case 4:
                    cpu.GPr[A0 + eaReg].u32 -= (uint)eaStep;
                    eaAddress = cpu.GPr[A0 + eaReg].u32;
                    break;
                case 5:
                    eaAddress = unchecked(cpu.GPr[A0 + eaReg].u32 + (uint)(short)eaExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[eaExt >> 12 & 15].u32;
                        if ((eaExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        eaAddress = unchecked(cpu.GPr[A0 + eaReg].u32 + index + (uint)(sbyte)eaExt);
                        break;
                    }
                case 7:
                    switch (eaReg)
                    {
                        case 0:
                            eaAddress = unchecked((uint)(short)eaExt);
                            break;
                        case 1:
                            eaAddress = eaExt;
                            break;
                        case 2:
                            eaAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)eaExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[eaExt >> 12 & 15].u32;
                                if ((eaExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                eaAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)eaExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint operand;
            switch (eaMode)
            {
                case 0:
                    operand = cpu.GPr[eaReg].u32;
                    break;
                case 1:
                    operand = cpu.GPr[A0 + eaReg].u32;
                    break;
                default:
                    if (eaEA == 60)
                        operand = eaExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(eaAddress, size * 8, out operand);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            operand &= mask;
            bool toMemory = (instruction.Form & 8) != 0;
            uint register = instruction.Reg2;
            uint a = toMemory ? operand : cpu.GPr[register].u32 & mask;
            uint b = toMemory ? cpu.GPr[register].u32 & mask : operand;
            uint value = unchecked(a - b) & mask;
            bool carryOut = (ulong)a < (ulong)b + 0u;
            bool overflow = ((a ^ b) & (a ^ value) & sign) != 0;
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C)) |
                (((value & mask) == 0) ? Z : 0) |
                ((value & sign) != 0 ? N : 0) |
                (overflow ? V : 0) |
                (carryOut ? C : 0));
            return 0;
        }

        private static int _ASM_ADDA(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int srcEA = (int)(instruction.Reg0);
            int srcMode = srcEA >> 3;
            int srcReg = srcEA & 7;
            uint srcExt = instruction.Reg1;
            uint srcAddress = 0;
            int srcStep = size == 1 && srcReg == 7 ? 2 : size;
            switch (srcMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    break;
                case 3:
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    cpu.GPr[A0 + srcReg].u32 += (uint)srcStep;
                    break;
                case 4:
                    cpu.GPr[A0 + srcReg].u32 -= (uint)srcStep;
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    break;
                case 5:
                    srcAddress = unchecked(cpu.GPr[A0 + srcReg].u32 + (uint)(short)srcExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[srcExt >> 12 & 15].u32;
                        if ((srcExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        srcAddress = unchecked(cpu.GPr[A0 + srcReg].u32 + index + (uint)(sbyte)srcExt);
                        break;
                    }
                case 7:
                    switch (srcReg)
                    {
                        case 0:
                            srcAddress = unchecked((uint)(short)srcExt);
                            break;
                        case 1:
                            srcAddress = srcExt;
                            break;
                        case 2:
                            srcAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)srcExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[srcExt >> 12 & 15].u32;
                                if ((srcExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                srcAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)srcExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint b;
            switch (srcMode)
            {
                case 0:
                    b = cpu.GPr[srcReg].u32;
                    break;
                case 1:
                    b = cpu.GPr[A0 + srcReg].u32;
                    break;
                default:
                    if (srcEA == 60)
                        b = srcExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(srcAddress, size * 8, out b);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            b &= mask;
            if (size == 2)
                b = unchecked((uint)(short)b);
            uint a = cpu.GPr[A0 + instruction.Reg2].u32;
            uint value = unchecked(a + b);
            cpu.GPr[A0 + instruction.Reg2].u32 = value;
            return 0;
        }

        private static int _ASM_SUBA(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int srcEA = (int)(instruction.Reg0);
            int srcMode = srcEA >> 3;
            int srcReg = srcEA & 7;
            uint srcExt = instruction.Reg1;
            uint srcAddress = 0;
            int srcStep = size == 1 && srcReg == 7 ? 2 : size;
            switch (srcMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    break;
                case 3:
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    cpu.GPr[A0 + srcReg].u32 += (uint)srcStep;
                    break;
                case 4:
                    cpu.GPr[A0 + srcReg].u32 -= (uint)srcStep;
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    break;
                case 5:
                    srcAddress = unchecked(cpu.GPr[A0 + srcReg].u32 + (uint)(short)srcExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[srcExt >> 12 & 15].u32;
                        if ((srcExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        srcAddress = unchecked(cpu.GPr[A0 + srcReg].u32 + index + (uint)(sbyte)srcExt);
                        break;
                    }
                case 7:
                    switch (srcReg)
                    {
                        case 0:
                            srcAddress = unchecked((uint)(short)srcExt);
                            break;
                        case 1:
                            srcAddress = srcExt;
                            break;
                        case 2:
                            srcAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)srcExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[srcExt >> 12 & 15].u32;
                                if ((srcExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                srcAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)srcExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint b;
            switch (srcMode)
            {
                case 0:
                    b = cpu.GPr[srcReg].u32;
                    break;
                case 1:
                    b = cpu.GPr[A0 + srcReg].u32;
                    break;
                default:
                    if (srcEA == 60)
                        b = srcExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(srcAddress, size * 8, out b);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            b &= mask;
            if (size == 2)
                b = unchecked((uint)(short)b);
            uint a = cpu.GPr[A0 + instruction.Reg2].u32;
            uint value = unchecked(a - b);
            cpu.GPr[A0 + instruction.Reg2].u32 = value;
            return 0;
        }

        private static int _ASM_CMPA(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int srcEA = (int)(instruction.Reg0);
            int srcMode = srcEA >> 3;
            int srcReg = srcEA & 7;
            uint srcExt = instruction.Reg1;
            uint srcAddress = 0;
            int srcStep = size == 1 && srcReg == 7 ? 2 : size;
            switch (srcMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    break;
                case 3:
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    cpu.GPr[A0 + srcReg].u32 += (uint)srcStep;
                    break;
                case 4:
                    cpu.GPr[A0 + srcReg].u32 -= (uint)srcStep;
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    break;
                case 5:
                    srcAddress = unchecked(cpu.GPr[A0 + srcReg].u32 + (uint)(short)srcExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[srcExt >> 12 & 15].u32;
                        if ((srcExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        srcAddress = unchecked(cpu.GPr[A0 + srcReg].u32 + index + (uint)(sbyte)srcExt);
                        break;
                    }
                case 7:
                    switch (srcReg)
                    {
                        case 0:
                            srcAddress = unchecked((uint)(short)srcExt);
                            break;
                        case 1:
                            srcAddress = srcExt;
                            break;
                        case 2:
                            srcAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)srcExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[srcExt >> 12 & 15].u32;
                                if ((srcExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                srcAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)srcExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint b;
            switch (srcMode)
            {
                case 0:
                    b = cpu.GPr[srcReg].u32;
                    break;
                case 1:
                    b = cpu.GPr[A0 + srcReg].u32;
                    break;
                default:
                    if (srcEA == 60)
                        b = srcExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(srcAddress, size * 8, out b);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            b &= mask;
            if (size == 2)
                b = unchecked((uint)(short)b);
            uint a = cpu.GPr[A0 + instruction.Reg2].u32;
            uint value = unchecked(a - b);
            mask = uint.MaxValue;
            sign = 0x80000000;
            bool carryOut = (ulong)a < (ulong)b + 0u;
            bool overflow = ((a ^ b) & (a ^ value) & sign) != 0;
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C)) |
                (((value & mask) == 0) ? Z : 0) |
                ((value & sign) != 0 ? N : 0) |
                (overflow ? V : 0) |
                (carryOut ? C : 0));
            return 0;
        }

        private static int _ASM_ORI(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            switch (instruction.Form)
            {
                case 16:
                    *cpu.SR = (ushort)((*cpu.SR & 0xFFE0) | ((*cpu.SR | instruction.Reg0) & 0x1F));
                    return 0;
                case 17:
                    if ((*cpu.SR & S) == 0)
                        return cpu.EnterException(8, cpu.runState->Address - instruction.Width, 0);
                    cpu.SetStatus((ushort)(*cpu.SR | instruction.Reg0));
                    return 0;
            }
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int dstEA = (int)(instruction.Reg0);
            int dstMode = dstEA >> 3;
            int dstReg = dstEA & 7;
            uint dstExt = instruction.Reg1;
            uint dstAddress = 0;
            int dstStep = size == 1 && dstReg == 7 ? 2 : size;
            switch (dstMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 3:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    cpu.GPr[A0 + dstReg].u32 += (uint)dstStep;
                    break;
                case 4:
                    cpu.GPr[A0 + dstReg].u32 -= (uint)dstStep;
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 5:
                    dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + (uint)(short)dstExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                        if ((dstExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + index + (uint)(sbyte)dstExt);
                        break;
                    }
                case 7:
                    switch (dstReg)
                    {
                        case 0:
                            dstAddress = unchecked((uint)(short)dstExt);
                            break;
                        case 1:
                            dstAddress = dstExt;
                            break;
                        case 2:
                            dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)dstExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                                if ((dstExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)dstExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint a;
            switch (dstMode)
            {
                case 0:
                    a = cpu.GPr[dstReg].u32;
                    break;
                case 1:
                    a = cpu.GPr[A0 + dstReg].u32;
                    break;
                default:
                    if (dstEA == 60)
                        a = dstExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(dstAddress, size * 8, out a);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            a &= mask;
            uint b = instruction.Reg2 & mask;
            uint value = unchecked(a | b) & mask;
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C)) |
                ((value & mask) == 0 ? Z : 0) |
                ((value & sign) != 0 ? N : 0));
            switch (dstMode)
            {
                case 0:
                    cpu.GPr[dstReg].u32 = (cpu.GPr[dstReg].u32 & ~mask) | (value & mask);
                    break;
                case 1:
                    cpu.GPr[A0 + dstReg].u32 = value;
                    break;
                default:
                    int writeStatus = cpu.tlb.TLB_Write(dstAddress, size * 8, value);
                    if (writeStatus < 0)
                        return writeStatus;
                    break;
            }
            return 0;
        }

        private static int _ASM_ANDI(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            switch (instruction.Form)
            {
                case 16:
                    *cpu.SR = (ushort)((*cpu.SR & 0xFFE0) | ((*cpu.SR & instruction.Reg0) & 0x1F));
                    return 0;
                case 17:
                    if ((*cpu.SR & S) == 0)
                        return cpu.EnterException(8, cpu.runState->Address - instruction.Width, 0);
                    cpu.SetStatus((ushort)(*cpu.SR & instruction.Reg0));
                    return 0;
            }
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int dstEA = (int)(instruction.Reg0);
            int dstMode = dstEA >> 3;
            int dstReg = dstEA & 7;
            uint dstExt = instruction.Reg1;
            uint dstAddress = 0;
            int dstStep = size == 1 && dstReg == 7 ? 2 : size;
            switch (dstMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 3:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    cpu.GPr[A0 + dstReg].u32 += (uint)dstStep;
                    break;
                case 4:
                    cpu.GPr[A0 + dstReg].u32 -= (uint)dstStep;
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 5:
                    dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + (uint)(short)dstExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                        if ((dstExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + index + (uint)(sbyte)dstExt);
                        break;
                    }
                case 7:
                    switch (dstReg)
                    {
                        case 0:
                            dstAddress = unchecked((uint)(short)dstExt);
                            break;
                        case 1:
                            dstAddress = dstExt;
                            break;
                        case 2:
                            dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)dstExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                                if ((dstExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)dstExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint a;
            switch (dstMode)
            {
                case 0:
                    a = cpu.GPr[dstReg].u32;
                    break;
                case 1:
                    a = cpu.GPr[A0 + dstReg].u32;
                    break;
                default:
                    if (dstEA == 60)
                        a = dstExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(dstAddress, size * 8, out a);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            a &= mask;
            uint b = instruction.Reg2 & mask;
            uint value = unchecked(a & b) & mask;
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C)) |
                ((value & mask) == 0 ? Z : 0) |
                ((value & sign) != 0 ? N : 0));
            switch (dstMode)
            {
                case 0:
                    cpu.GPr[dstReg].u32 = (cpu.GPr[dstReg].u32 & ~mask) | (value & mask);
                    break;
                case 1:
                    cpu.GPr[A0 + dstReg].u32 = value;
                    break;
                default:
                    int writeStatus = cpu.tlb.TLB_Write(dstAddress, size * 8, value);
                    if (writeStatus < 0)
                        return writeStatus;
                    break;
            }
            return 0;
        }

        private static int _ASM_EORI(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            switch (instruction.Form)
            {
                case 16:
                    *cpu.SR = (ushort)((*cpu.SR & 0xFFE0) | ((*cpu.SR ^ instruction.Reg0) & 0x1F));
                    return 0;
                case 17:
                    if ((*cpu.SR & S) == 0)
                        return cpu.EnterException(8, cpu.runState->Address - instruction.Width, 0);
                    cpu.SetStatus((ushort)(*cpu.SR ^ instruction.Reg0));
                    return 0;
            }
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int dstEA = (int)(instruction.Reg0);
            int dstMode = dstEA >> 3;
            int dstReg = dstEA & 7;
            uint dstExt = instruction.Reg1;
            uint dstAddress = 0;
            int dstStep = size == 1 && dstReg == 7 ? 2 : size;
            switch (dstMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 3:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    cpu.GPr[A0 + dstReg].u32 += (uint)dstStep;
                    break;
                case 4:
                    cpu.GPr[A0 + dstReg].u32 -= (uint)dstStep;
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 5:
                    dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + (uint)(short)dstExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                        if ((dstExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + index + (uint)(sbyte)dstExt);
                        break;
                    }
                case 7:
                    switch (dstReg)
                    {
                        case 0:
                            dstAddress = unchecked((uint)(short)dstExt);
                            break;
                        case 1:
                            dstAddress = dstExt;
                            break;
                        case 2:
                            dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)dstExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                                if ((dstExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)dstExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint a;
            switch (dstMode)
            {
                case 0:
                    a = cpu.GPr[dstReg].u32;
                    break;
                case 1:
                    a = cpu.GPr[A0 + dstReg].u32;
                    break;
                default:
                    if (dstEA == 60)
                        a = dstExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(dstAddress, size * 8, out a);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            a &= mask;
            uint b = instruction.Reg2 & mask;
            uint value = unchecked(a ^ b) & mask;
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C)) |
                ((value & mask) == 0 ? Z : 0) |
                ((value & sign) != 0 ? N : 0));
            switch (dstMode)
            {
                case 0:
                    cpu.GPr[dstReg].u32 = (cpu.GPr[dstReg].u32 & ~mask) | (value & mask);
                    break;
                case 1:
                    cpu.GPr[A0 + dstReg].u32 = value;
                    break;
                default:
                    int writeStatus = cpu.tlb.TLB_Write(dstAddress, size * 8, value);
                    if (writeStatus < 0)
                        return writeStatus;
                    break;
            }
            return 0;
        }

        private static int _ASM_ADDI(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int dstEA = (int)(instruction.Reg0);
            int dstMode = dstEA >> 3;
            int dstReg = dstEA & 7;
            uint dstExt = instruction.Reg1;
            uint dstAddress = 0;
            int dstStep = size == 1 && dstReg == 7 ? 2 : size;
            switch (dstMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 3:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    cpu.GPr[A0 + dstReg].u32 += (uint)dstStep;
                    break;
                case 4:
                    cpu.GPr[A0 + dstReg].u32 -= (uint)dstStep;
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 5:
                    dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + (uint)(short)dstExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                        if ((dstExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + index + (uint)(sbyte)dstExt);
                        break;
                    }
                case 7:
                    switch (dstReg)
                    {
                        case 0:
                            dstAddress = unchecked((uint)(short)dstExt);
                            break;
                        case 1:
                            dstAddress = dstExt;
                            break;
                        case 2:
                            dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)dstExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                                if ((dstExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)dstExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint a;
            switch (dstMode)
            {
                case 0:
                    a = cpu.GPr[dstReg].u32;
                    break;
                case 1:
                    a = cpu.GPr[A0 + dstReg].u32;
                    break;
                default:
                    if (dstEA == 60)
                        a = dstExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(dstAddress, size * 8, out a);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            a &= mask;
            uint b = instruction.Reg2 & mask;
            uint value = unchecked(a + b) & mask;
            bool carryOut = (ulong)a + b + 0u > mask;
            bool overflow = (~(a ^ b) & (a ^ value) & sign) != 0;
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C | X)) |
                (((value & mask) == 0) ? Z : 0) |
                ((value & sign) != 0 ? N : 0) |
                (overflow ? V : 0) |
                (carryOut ? (C | X) : 0));
            switch (dstMode)
            {
                case 0:
                    cpu.GPr[dstReg].u32 = (cpu.GPr[dstReg].u32 & ~mask) | (value & mask);
                    break;
                case 1:
                    cpu.GPr[A0 + dstReg].u32 = value;
                    break;
                default:
                    int writeStatus = cpu.tlb.TLB_Write(dstAddress, size * 8, value);
                    if (writeStatus < 0)
                        return writeStatus;
                    break;
            }
            return 0;
        }

        private static int _ASM_SUBI(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int dstEA = (int)(instruction.Reg0);
            int dstMode = dstEA >> 3;
            int dstReg = dstEA & 7;
            uint dstExt = instruction.Reg1;
            uint dstAddress = 0;
            int dstStep = size == 1 && dstReg == 7 ? 2 : size;
            switch (dstMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 3:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    cpu.GPr[A0 + dstReg].u32 += (uint)dstStep;
                    break;
                case 4:
                    cpu.GPr[A0 + dstReg].u32 -= (uint)dstStep;
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 5:
                    dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + (uint)(short)dstExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                        if ((dstExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + index + (uint)(sbyte)dstExt);
                        break;
                    }
                case 7:
                    switch (dstReg)
                    {
                        case 0:
                            dstAddress = unchecked((uint)(short)dstExt);
                            break;
                        case 1:
                            dstAddress = dstExt;
                            break;
                        case 2:
                            dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)dstExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                                if ((dstExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)dstExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint a;
            switch (dstMode)
            {
                case 0:
                    a = cpu.GPr[dstReg].u32;
                    break;
                case 1:
                    a = cpu.GPr[A0 + dstReg].u32;
                    break;
                default:
                    if (dstEA == 60)
                        a = dstExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(dstAddress, size * 8, out a);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            a &= mask;
            uint b = instruction.Reg2 & mask;
            uint value = unchecked(a - b) & mask;
            bool carryOut = (ulong)a < (ulong)b + 0u;
            bool overflow = ((a ^ b) & (a ^ value) & sign) != 0;
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C | X)) |
                (((value & mask) == 0) ? Z : 0) |
                ((value & sign) != 0 ? N : 0) |
                (overflow ? V : 0) |
                (carryOut ? (C | X) : 0));
            switch (dstMode)
            {
                case 0:
                    cpu.GPr[dstReg].u32 = (cpu.GPr[dstReg].u32 & ~mask) | (value & mask);
                    break;
                case 1:
                    cpu.GPr[A0 + dstReg].u32 = value;
                    break;
                default:
                    int writeStatus = cpu.tlb.TLB_Write(dstAddress, size * 8, value);
                    if (writeStatus < 0)
                        return writeStatus;
                    break;
            }
            return 0;
        }

        private static int _ASM_CMPI(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int dstEA = (int)(instruction.Reg0);
            int dstMode = dstEA >> 3;
            int dstReg = dstEA & 7;
            uint dstExt = instruction.Reg1;
            uint dstAddress = 0;
            int dstStep = size == 1 && dstReg == 7 ? 2 : size;
            switch (dstMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 3:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    cpu.GPr[A0 + dstReg].u32 += (uint)dstStep;
                    break;
                case 4:
                    cpu.GPr[A0 + dstReg].u32 -= (uint)dstStep;
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 5:
                    dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + (uint)(short)dstExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                        if ((dstExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + index + (uint)(sbyte)dstExt);
                        break;
                    }
                case 7:
                    switch (dstReg)
                    {
                        case 0:
                            dstAddress = unchecked((uint)(short)dstExt);
                            break;
                        case 1:
                            dstAddress = dstExt;
                            break;
                        case 2:
                            dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)dstExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                                if ((dstExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)dstExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint a;
            switch (dstMode)
            {
                case 0:
                    a = cpu.GPr[dstReg].u32;
                    break;
                case 1:
                    a = cpu.GPr[A0 + dstReg].u32;
                    break;
                default:
                    if (dstEA == 60)
                        a = dstExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(dstAddress, size * 8, out a);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            a &= mask;
            uint b = instruction.Reg2 & mask;
            uint value = unchecked(a - b) & mask;
            bool carryOut = (ulong)a < (ulong)b + 0u;
            bool overflow = ((a ^ b) & (a ^ value) & sign) != 0;
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C)) |
                (((value & mask) == 0) ? Z : 0) |
                ((value & sign) != 0 ? N : 0) |
                (overflow ? V : 0) |
                (carryOut ? C : 0));
            return 0;
        }

        private static int _ASM_ADDQ(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            uint b = instruction.Reg2 == 0 ? 8u : instruction.Reg2;
            if ((instruction.Reg0 >> 3) == 1)
            {
                cpu.GPr[A0 + (instruction.Reg0 & 7)].u32 += b;
                return 0;
            }
            int dstEA = (int)(instruction.Reg0);
            int dstMode = dstEA >> 3;
            int dstReg = dstEA & 7;
            uint dstExt = instruction.Reg1;
            uint dstAddress = 0;
            int dstStep = size == 1 && dstReg == 7 ? 2 : size;
            switch (dstMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 3:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    cpu.GPr[A0 + dstReg].u32 += (uint)dstStep;
                    break;
                case 4:
                    cpu.GPr[A0 + dstReg].u32 -= (uint)dstStep;
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 5:
                    dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + (uint)(short)dstExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                        if ((dstExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + index + (uint)(sbyte)dstExt);
                        break;
                    }
                case 7:
                    switch (dstReg)
                    {
                        case 0:
                            dstAddress = unchecked((uint)(short)dstExt);
                            break;
                        case 1:
                            dstAddress = dstExt;
                            break;
                        case 2:
                            dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)dstExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                                if ((dstExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)dstExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint a;
            switch (dstMode)
            {
                case 0:
                    a = cpu.GPr[dstReg].u32;
                    break;
                case 1:
                    a = cpu.GPr[A0 + dstReg].u32;
                    break;
                default:
                    if (dstEA == 60)
                        a = dstExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(dstAddress, size * 8, out a);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            a &= mask;
            uint value = unchecked(a + b) & mask;
            bool carryOut = (ulong)a + b + 0u > mask;
            bool overflow = (~(a ^ b) & (a ^ value) & sign) != 0;
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C | X)) |
                (((value & mask) == 0) ? Z : 0) |
                ((value & sign) != 0 ? N : 0) |
                (overflow ? V : 0) |
                (carryOut ? (C | X) : 0));
            switch (dstMode)
            {
                case 0:
                    cpu.GPr[dstReg].u32 = (cpu.GPr[dstReg].u32 & ~mask) | (value & mask);
                    break;
                case 1:
                    cpu.GPr[A0 + dstReg].u32 = value;
                    break;
                default:
                    int writeStatus = cpu.tlb.TLB_Write(dstAddress, size * 8, value);
                    if (writeStatus < 0)
                        return writeStatus;
                    break;
            }
            return 0;
        }

        private static int _ASM_SUBQ(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            uint b = instruction.Reg2 == 0 ? 8u : instruction.Reg2;
            if ((instruction.Reg0 >> 3) == 1)
            {
                cpu.GPr[A0 + (instruction.Reg0 & 7)].u32 -= b;
                return 0;
            }
            int dstEA = (int)(instruction.Reg0);
            int dstMode = dstEA >> 3;
            int dstReg = dstEA & 7;
            uint dstExt = instruction.Reg1;
            uint dstAddress = 0;
            int dstStep = size == 1 && dstReg == 7 ? 2 : size;
            switch (dstMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 3:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    cpu.GPr[A0 + dstReg].u32 += (uint)dstStep;
                    break;
                case 4:
                    cpu.GPr[A0 + dstReg].u32 -= (uint)dstStep;
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 5:
                    dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + (uint)(short)dstExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                        if ((dstExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + index + (uint)(sbyte)dstExt);
                        break;
                    }
                case 7:
                    switch (dstReg)
                    {
                        case 0:
                            dstAddress = unchecked((uint)(short)dstExt);
                            break;
                        case 1:
                            dstAddress = dstExt;
                            break;
                        case 2:
                            dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)dstExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                                if ((dstExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)dstExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint a;
            switch (dstMode)
            {
                case 0:
                    a = cpu.GPr[dstReg].u32;
                    break;
                case 1:
                    a = cpu.GPr[A0 + dstReg].u32;
                    break;
                default:
                    if (dstEA == 60)
                        a = dstExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(dstAddress, size * 8, out a);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            a &= mask;
            uint value = unchecked(a - b) & mask;
            bool carryOut = (ulong)a < (ulong)b + 0u;
            bool overflow = ((a ^ b) & (a ^ value) & sign) != 0;
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C | X)) |
                (((value & mask) == 0) ? Z : 0) |
                ((value & sign) != 0 ? N : 0) |
                (overflow ? V : 0) |
                (carryOut ? (C | X) : 0));
            switch (dstMode)
            {
                case 0:
                    cpu.GPr[dstReg].u32 = (cpu.GPr[dstReg].u32 & ~mask) | (value & mask);
                    break;
                case 1:
                    cpu.GPr[A0 + dstReg].u32 = value;
                    break;
                default:
                    int writeStatus = cpu.tlb.TLB_Write(dstAddress, size * 8, value);
                    if (writeStatus < 0)
                        return writeStatus;
                    break;
            }
            return 0;
        }

        private static int _ASM_BTST(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int dstEA = (int)(instruction.Reg0);
            int dstMode = dstEA >> 3;
            int dstReg = dstEA & 7;
            uint dstExt = instruction.Reg1;
            uint dstAddress = 0;
            int dstStep = size == 1 && dstReg == 7 ? 2 : size;
            switch (dstMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 3:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    cpu.GPr[A0 + dstReg].u32 += (uint)dstStep;
                    break;
                case 4:
                    cpu.GPr[A0 + dstReg].u32 -= (uint)dstStep;
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 5:
                    dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + (uint)(short)dstExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                        if ((dstExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + index + (uint)(sbyte)dstExt);
                        break;
                    }
                case 7:
                    switch (dstReg)
                    {
                        case 0:
                            dstAddress = unchecked((uint)(short)dstExt);
                            break;
                        case 1:
                            dstAddress = dstExt;
                            break;
                        case 2:
                            dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)dstExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                                if ((dstExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)dstExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint value;
            switch (dstMode)
            {
                case 0:
                    value = cpu.GPr[dstReg].u32;
                    break;
                case 1:
                    value = cpu.GPr[A0 + dstReg].u32;
                    break;
                default:
                    if (dstEA == 60)
                        value = dstExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(dstAddress, size * 8, out value);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            value &= mask;
            uint bit = (instruction.Form & 8) != 0 ? instruction.Reg2 : cpu.GPr[instruction.Reg2].u32;
            uint bitMask = 1u << (int)(bit & (size == 4 ? 31u : 7u));
            *cpu.SR = (ushort)((*cpu.SR & ~Z) | ((value & bitMask) == 0 ? Z : 0));
            return 0;
        }

        private static int _ASM_BCHG(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int dstEA = (int)(instruction.Reg0);
            int dstMode = dstEA >> 3;
            int dstReg = dstEA & 7;
            uint dstExt = instruction.Reg1;
            uint dstAddress = 0;
            int dstStep = size == 1 && dstReg == 7 ? 2 : size;
            switch (dstMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 3:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    cpu.GPr[A0 + dstReg].u32 += (uint)dstStep;
                    break;
                case 4:
                    cpu.GPr[A0 + dstReg].u32 -= (uint)dstStep;
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 5:
                    dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + (uint)(short)dstExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                        if ((dstExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + index + (uint)(sbyte)dstExt);
                        break;
                    }
                case 7:
                    switch (dstReg)
                    {
                        case 0:
                            dstAddress = unchecked((uint)(short)dstExt);
                            break;
                        case 1:
                            dstAddress = dstExt;
                            break;
                        case 2:
                            dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)dstExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                                if ((dstExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)dstExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint value;
            switch (dstMode)
            {
                case 0:
                    value = cpu.GPr[dstReg].u32;
                    break;
                case 1:
                    value = cpu.GPr[A0 + dstReg].u32;
                    break;
                default:
                    if (dstEA == 60)
                        value = dstExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(dstAddress, size * 8, out value);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            value &= mask;
            uint bit = (instruction.Form & 8) != 0 ? instruction.Reg2 : cpu.GPr[instruction.Reg2].u32;
            uint bitMask = 1u << (int)(bit & (size == 4 ? 31u : 7u));
            if (dstMode == 0)
                cpu.Cycles += ISA.BitRegisterAdjust(bit);
            *cpu.SR = (ushort)((*cpu.SR & ~Z) | ((value & bitMask) == 0 ? Z : 0));
            value ^= bitMask;
            switch (dstMode)
            {
                case 0:
                    cpu.GPr[dstReg].u32 = (cpu.GPr[dstReg].u32 & ~mask) | (value & mask);
                    break;
                case 1:
                    cpu.GPr[A0 + dstReg].u32 = value;
                    break;
                default:
                    int writeStatus = cpu.tlb.TLB_Write(dstAddress, size * 8, value);
                    if (writeStatus < 0)
                        return writeStatus;
                    break;
            }
            return 0;
        }

        private static int _ASM_BCLR(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int dstEA = (int)(instruction.Reg0);
            int dstMode = dstEA >> 3;
            int dstReg = dstEA & 7;
            uint dstExt = instruction.Reg1;
            uint dstAddress = 0;
            int dstStep = size == 1 && dstReg == 7 ? 2 : size;
            switch (dstMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 3:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    cpu.GPr[A0 + dstReg].u32 += (uint)dstStep;
                    break;
                case 4:
                    cpu.GPr[A0 + dstReg].u32 -= (uint)dstStep;
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 5:
                    dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + (uint)(short)dstExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                        if ((dstExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + index + (uint)(sbyte)dstExt);
                        break;
                    }
                case 7:
                    switch (dstReg)
                    {
                        case 0:
                            dstAddress = unchecked((uint)(short)dstExt);
                            break;
                        case 1:
                            dstAddress = dstExt;
                            break;
                        case 2:
                            dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)dstExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                                if ((dstExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)dstExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint value;
            switch (dstMode)
            {
                case 0:
                    value = cpu.GPr[dstReg].u32;
                    break;
                case 1:
                    value = cpu.GPr[A0 + dstReg].u32;
                    break;
                default:
                    if (dstEA == 60)
                        value = dstExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(dstAddress, size * 8, out value);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            value &= mask;
            uint bit = (instruction.Form & 8) != 0 ? instruction.Reg2 : cpu.GPr[instruction.Reg2].u32;
            uint bitMask = 1u << (int)(bit & (size == 4 ? 31u : 7u));
            if (dstMode == 0)
                cpu.Cycles += ISA.BitRegisterAdjust(bit);
            *cpu.SR = (ushort)((*cpu.SR & ~Z) | ((value & bitMask) == 0 ? Z : 0));
            value &= ~bitMask;
            switch (dstMode)
            {
                case 0:
                    cpu.GPr[dstReg].u32 = (cpu.GPr[dstReg].u32 & ~mask) | (value & mask);
                    break;
                case 1:
                    cpu.GPr[A0 + dstReg].u32 = value;
                    break;
                default:
                    int writeStatus = cpu.tlb.TLB_Write(dstAddress, size * 8, value);
                    if (writeStatus < 0)
                        return writeStatus;
                    break;
            }
            return 0;
        }

        private static int _ASM_BSET(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int dstEA = (int)(instruction.Reg0);
            int dstMode = dstEA >> 3;
            int dstReg = dstEA & 7;
            uint dstExt = instruction.Reg1;
            uint dstAddress = 0;
            int dstStep = size == 1 && dstReg == 7 ? 2 : size;
            switch (dstMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 3:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    cpu.GPr[A0 + dstReg].u32 += (uint)dstStep;
                    break;
                case 4:
                    cpu.GPr[A0 + dstReg].u32 -= (uint)dstStep;
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 5:
                    dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + (uint)(short)dstExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                        if ((dstExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + index + (uint)(sbyte)dstExt);
                        break;
                    }
                case 7:
                    switch (dstReg)
                    {
                        case 0:
                            dstAddress = unchecked((uint)(short)dstExt);
                            break;
                        case 1:
                            dstAddress = dstExt;
                            break;
                        case 2:
                            dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)dstExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                                if ((dstExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)dstExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint value;
            switch (dstMode)
            {
                case 0:
                    value = cpu.GPr[dstReg].u32;
                    break;
                case 1:
                    value = cpu.GPr[A0 + dstReg].u32;
                    break;
                default:
                    if (dstEA == 60)
                        value = dstExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(dstAddress, size * 8, out value);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            value &= mask;
            uint bit = (instruction.Form & 8) != 0 ? instruction.Reg2 : cpu.GPr[instruction.Reg2].u32;
            uint bitMask = 1u << (int)(bit & (size == 4 ? 31u : 7u));
            if (dstMode == 0)
                cpu.Cycles += ISA.BitRegisterAdjust(bit);
            *cpu.SR = (ushort)((*cpu.SR & ~Z) | ((value & bitMask) == 0 ? Z : 0));
            value |= bitMask;
            switch (dstMode)
            {
                case 0:
                    cpu.GPr[dstReg].u32 = (cpu.GPr[dstReg].u32 & ~mask) | (value & mask);
                    break;
                case 1:
                    cpu.GPr[A0 + dstReg].u32 = value;
                    break;
                default:
                    int writeStatus = cpu.tlb.TLB_Write(dstAddress, size * 8, value);
                    if (writeStatus < 0)
                        return writeStatus;
                    break;
            }
            return 0;
        }

        private static int _ASM_MULS(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int srcEA = (int)(instruction.Reg0);
            int srcMode = srcEA >> 3;
            int srcReg = srcEA & 7;
            uint srcExt = instruction.Reg1;
            uint srcAddress = 0;
            int srcStep = size == 1 && srcReg == 7 ? 2 : size;
            switch (srcMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    break;
                case 3:
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    cpu.GPr[A0 + srcReg].u32 += (uint)srcStep;
                    break;
                case 4:
                    cpu.GPr[A0 + srcReg].u32 -= (uint)srcStep;
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    break;
                case 5:
                    srcAddress = unchecked(cpu.GPr[A0 + srcReg].u32 + (uint)(short)srcExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[srcExt >> 12 & 15].u32;
                        if ((srcExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        srcAddress = unchecked(cpu.GPr[A0 + srcReg].u32 + index + (uint)(sbyte)srcExt);
                        break;
                    }
                case 7:
                    switch (srcReg)
                    {
                        case 0:
                            srcAddress = unchecked((uint)(short)srcExt);
                            break;
                        case 1:
                            srcAddress = srcExt;
                            break;
                        case 2:
                            srcAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)srcExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[srcExt >> 12 & 15].u32;
                                if ((srcExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                srcAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)srcExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint source;
            switch (srcMode)
            {
                case 0:
                    source = cpu.GPr[srcReg].u32;
                    break;
                case 1:
                    source = cpu.GPr[A0 + srcReg].u32;
                    break;
                default:
                    if (srcEA == 60)
                        source = srcExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(srcAddress, size * 8, out source);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            source &= mask;
            cpu.Cycles += ISA.MulsCycles(source);
            uint target = cpu.GPr[instruction.Reg2].u32;
            uint value = unchecked((uint)((short)source * (short)target));
            cpu.GPr[instruction.Reg2].u32 = value;
            mask = uint.MaxValue;
            sign = 0x80000000;
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C)) |
                ((value & mask) == 0 ? Z : 0) |
                ((value & sign) != 0 ? N : 0));
            return 0;
        }

        private static int _ASM_MULU(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int srcEA = (int)(instruction.Reg0);
            int srcMode = srcEA >> 3;
            int srcReg = srcEA & 7;
            uint srcExt = instruction.Reg1;
            uint srcAddress = 0;
            int srcStep = size == 1 && srcReg == 7 ? 2 : size;
            switch (srcMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    break;
                case 3:
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    cpu.GPr[A0 + srcReg].u32 += (uint)srcStep;
                    break;
                case 4:
                    cpu.GPr[A0 + srcReg].u32 -= (uint)srcStep;
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    break;
                case 5:
                    srcAddress = unchecked(cpu.GPr[A0 + srcReg].u32 + (uint)(short)srcExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[srcExt >> 12 & 15].u32;
                        if ((srcExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        srcAddress = unchecked(cpu.GPr[A0 + srcReg].u32 + index + (uint)(sbyte)srcExt);
                        break;
                    }
                case 7:
                    switch (srcReg)
                    {
                        case 0:
                            srcAddress = unchecked((uint)(short)srcExt);
                            break;
                        case 1:
                            srcAddress = srcExt;
                            break;
                        case 2:
                            srcAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)srcExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[srcExt >> 12 & 15].u32;
                                if ((srcExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                srcAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)srcExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint source;
            switch (srcMode)
            {
                case 0:
                    source = cpu.GPr[srcReg].u32;
                    break;
                case 1:
                    source = cpu.GPr[A0 + srcReg].u32;
                    break;
                default:
                    if (srcEA == 60)
                        source = srcExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(srcAddress, size * 8, out source);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            source &= mask;
            cpu.Cycles += ISA.MuluCycles(source);
            uint target = cpu.GPr[instruction.Reg2].u32;
            uint value = (source * (target & 0xFFFF));
            cpu.GPr[instruction.Reg2].u32 = value;
            mask = uint.MaxValue;
            sign = 0x80000000;
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C)) |
                ((value & mask) == 0 ? Z : 0) |
                ((value & sign) != 0 ? N : 0));
            return 0;
        }

        private static int _ASM_DIVS(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int srcEA = (int)(instruction.Reg0);
            int srcMode = srcEA >> 3;
            int srcReg = srcEA & 7;
            uint srcExt = instruction.Reg1;
            uint srcAddress = 0;
            int srcStep = size == 1 && srcReg == 7 ? 2 : size;
            switch (srcMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    break;
                case 3:
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    cpu.GPr[A0 + srcReg].u32 += (uint)srcStep;
                    break;
                case 4:
                    cpu.GPr[A0 + srcReg].u32 -= (uint)srcStep;
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    break;
                case 5:
                    srcAddress = unchecked(cpu.GPr[A0 + srcReg].u32 + (uint)(short)srcExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[srcExt >> 12 & 15].u32;
                        if ((srcExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        srcAddress = unchecked(cpu.GPr[A0 + srcReg].u32 + index + (uint)(sbyte)srcExt);
                        break;
                    }
                case 7:
                    switch (srcReg)
                    {
                        case 0:
                            srcAddress = unchecked((uint)(short)srcExt);
                            break;
                        case 1:
                            srcAddress = srcExt;
                            break;
                        case 2:
                            srcAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)srcExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[srcExt >> 12 & 15].u32;
                                if ((srcExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                srcAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)srcExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint source;
            switch (srcMode)
            {
                case 0:
                    source = cpu.GPr[srcReg].u32;
                    break;
                case 1:
                    source = cpu.GPr[A0 + srcReg].u32;
                    break;
                default:
                    if (srcEA == 60)
                        source = srcExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(srcAddress, size * 8, out source);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            source &= mask;
            uint target = cpu.GPr[instruction.Reg2].u32;
            if (source == 0)
                return cpu.EnterException(5, cpu.runState->Address, 0);
            cpu.Cycles += ISA.DivsCycles((int)target, (short)source);
            *cpu.SR &= unchecked((ushort)~(C | V));
            long quotient = (int)target / (long)(short)source;
            long remainder = (int)target % (long)(short)source;
            if (quotient < short.MinValue || quotient > short.MaxValue)
            {
                *cpu.SR |= V;
                return 0;
            }
            uint value = (ushort)quotient;
            cpu.GPr[instruction.Reg2].u32 = ((uint)(ushort)remainder << 16) | value;
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C)) |
                ((value & mask) == 0 ? Z : 0) |
                ((value & sign) != 0 ? N : 0));
            return 0;
        }

        private static int _ASM_DIVU(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int srcEA = (int)(instruction.Reg0);
            int srcMode = srcEA >> 3;
            int srcReg = srcEA & 7;
            uint srcExt = instruction.Reg1;
            uint srcAddress = 0;
            int srcStep = size == 1 && srcReg == 7 ? 2 : size;
            switch (srcMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    break;
                case 3:
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    cpu.GPr[A0 + srcReg].u32 += (uint)srcStep;
                    break;
                case 4:
                    cpu.GPr[A0 + srcReg].u32 -= (uint)srcStep;
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    break;
                case 5:
                    srcAddress = unchecked(cpu.GPr[A0 + srcReg].u32 + (uint)(short)srcExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[srcExt >> 12 & 15].u32;
                        if ((srcExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        srcAddress = unchecked(cpu.GPr[A0 + srcReg].u32 + index + (uint)(sbyte)srcExt);
                        break;
                    }
                case 7:
                    switch (srcReg)
                    {
                        case 0:
                            srcAddress = unchecked((uint)(short)srcExt);
                            break;
                        case 1:
                            srcAddress = srcExt;
                            break;
                        case 2:
                            srcAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)srcExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[srcExt >> 12 & 15].u32;
                                if ((srcExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                srcAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)srcExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint source;
            switch (srcMode)
            {
                case 0:
                    source = cpu.GPr[srcReg].u32;
                    break;
                case 1:
                    source = cpu.GPr[A0 + srcReg].u32;
                    break;
                default:
                    if (srcEA == 60)
                        source = srcExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(srcAddress, size * 8, out source);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            source &= mask;
            uint target = cpu.GPr[instruction.Reg2].u32;
            if (source == 0)
                return cpu.EnterException(5, cpu.runState->Address, 0);
            cpu.Cycles += ISA.DivuCycles(target, (ushort)source);
            *cpu.SR &= unchecked((ushort)~(C | V));
            uint quotient = target / source;
            uint remainder = target % source;
            if (quotient > 0xFFFF)
            {
                *cpu.SR |= V;
                return 0;
            }
            uint value = quotient;
            cpu.GPr[instruction.Reg2].u32 = (remainder << 16) | value;
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C)) |
                ((value & mask) == 0 ? Z : 0) |
                ((value & sign) != 0 ? N : 0));
            return 0;
        }

        private static int _ASM_SWAP(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            uint value = cpu.GPr[instruction.Reg0].u32;
            value = (value << 16) | (value >> 16);
            cpu.GPr[instruction.Reg0].u32 = value;
            uint mask = uint.MaxValue;
            uint sign = 0x80000000;
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C)) |
                ((value & mask) == 0 ? Z : 0) |
                ((value & sign) != 0 ? N : 0));
            return 0;
        }

        private static int _ASM_EXT(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            uint value;
            if (size == 2)
            {
                value = unchecked((ushort)(sbyte)cpu.GPr[instruction.Reg0].u8);
                cpu.GPr[instruction.Reg0].u16 = (ushort)value;
            }
            else
            {
                value = unchecked((uint)(short)cpu.GPr[instruction.Reg0].u16);
                cpu.GPr[instruction.Reg0].u32 = value;
            }
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C)) |
                ((value & mask) == 0 ? Z : 0) |
                ((value & sign) != 0 ? N : 0));
            return 0;
        }

        private static int _ASM_EXG(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int a = (int)instruction.Reg0;
            int b = (int)instruction.Reg1;
            switch (instruction.Form)
            {
                case 1:
                    a += A0;
                    b += A0;
                    break;
                case 2:
                    a += A0;
                    break;
            }
            uint value = cpu.GPr[a].u32;
            cpu.GPr[a].u32 = cpu.GPr[b].u32;
            cpu.GPr[b].u32 = value;
            return 0;
        }

        private static int _ASM_MOVESR(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = 2;
            uint mask = 0xFFFF;
            if (instruction.Form == 2 && (*cpu.SR & S) == 0)
                return cpu.EnterException(8, cpu.runState->Address - instruction.Width, 0);
            int eaEA = (int)(instruction.Reg0);
            int eaMode = eaEA >> 3;
            int eaReg = eaEA & 7;
            uint eaExt = instruction.Reg1;
            uint eaAddress = 0;
            int eaStep = size == 1 && eaReg == 7 ? 2 : size;
            switch (eaMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    eaAddress = cpu.GPr[A0 + eaReg].u32;
                    break;
                case 3:
                    eaAddress = cpu.GPr[A0 + eaReg].u32;
                    cpu.GPr[A0 + eaReg].u32 += (uint)eaStep;
                    break;
                case 4:
                    cpu.GPr[A0 + eaReg].u32 -= (uint)eaStep;
                    eaAddress = cpu.GPr[A0 + eaReg].u32;
                    break;
                case 5:
                    eaAddress = unchecked(cpu.GPr[A0 + eaReg].u32 + (uint)(short)eaExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[eaExt >> 12 & 15].u32;
                        if ((eaExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        eaAddress = unchecked(cpu.GPr[A0 + eaReg].u32 + index + (uint)(sbyte)eaExt);
                        break;
                    }
                case 7:
                    switch (eaReg)
                    {
                        case 0:
                            eaAddress = unchecked((uint)(short)eaExt);
                            break;
                        case 1:
                            eaAddress = eaExt;
                            break;
                        case 2:
                            eaAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)eaExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[eaExt >> 12 & 15].u32;
                                if ((eaExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                eaAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)eaExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            if (instruction.Form == 0)
            {
                uint value = *cpu.SR;
                switch (eaMode)
                {
                    case 0:
                        cpu.GPr[eaReg].u32 = (cpu.GPr[eaReg].u32 & ~mask) | (value & mask);
                        break;
                    case 1:
                        cpu.GPr[A0 + eaReg].u32 = value;
                        break;
                    default:
                        int writeStatus = cpu.tlb.TLB_Write(eaAddress, size * 8, value);
                        if (writeStatus < 0)
                            return writeStatus;
                        break;
                }
            }
            else
            {
                uint value;
                switch (eaMode)
                {
                    case 0:
                        value = cpu.GPr[eaReg].u32;
                        break;
                    case 1:
                        value = cpu.GPr[A0 + eaReg].u32;
                        break;
                    default:
                        if (eaEA == 60)
                            value = eaExt;
                        else
                        {
                            int status = cpu.tlb.TLB_Read(eaAddress, size * 8, out value);
                            if (status < 0)
                                return status;
                        }
                        break;
                }
                value &= mask;
                if (instruction.Form == 1)
                    *cpu.SR = (ushort)((*cpu.SR & 0xFFE0) | (value & 31));
                else
                    cpu.SetStatus((ushort)value);
            }
            return 0;
        }

        private static int _ASM_MOVEUSP(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            if ((*cpu.SR & S) == 0)
                return cpu.EnterException(8, cpu.runState->Address - instruction.Width, 0);
            if (instruction.Form == 0)
                cpu.GPr[USP].u32 = cpu.GPr[A0 + instruction.Reg0].u32;
            else
                cpu.GPr[A0 + instruction.Reg0].u32 = cpu.GPr[USP].u32;
            return 0;
        }

        private static int _ASM_MOVEM(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int eaEA = (int)(instruction.Reg0);
            int eaMode = eaEA >> 3;
            int eaReg = eaEA & 7;
            uint eaExt = instruction.Reg1;
            uint eaAddress = 0;
            int eaStep = size == 1 && eaReg == 7 ? 2 : size;
            switch (eaMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    eaAddress = cpu.GPr[A0 + eaReg].u32;
                    break;
                case 3:
                    eaAddress = cpu.GPr[A0 + eaReg].u32;
                    break;
                case 4:
                    eaAddress = cpu.GPr[A0 + eaReg].u32;
                    break;
                case 5:
                    eaAddress = unchecked(cpu.GPr[A0 + eaReg].u32 + (uint)(short)eaExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[eaExt >> 12 & 15].u32;
                        if ((eaExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        eaAddress = unchecked(cpu.GPr[A0 + eaReg].u32 + index + (uint)(sbyte)eaExt);
                        break;
                    }
                case 7:
                    switch (eaReg)
                    {
                        case 0:
                            eaAddress = unchecked((uint)(short)eaExt);
                            break;
                        case 1:
                            eaAddress = eaExt;
                            break;
                        case 2:
                            eaAddress = unchecked(cpu.runState->Address - instruction.Width + 4u + (uint)(short)eaExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[eaExt >> 12 & 15].u32;
                                if ((eaExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                eaAddress = unchecked(cpu.runState->Address - instruction.Width + 4u + index + (uint)(sbyte)eaExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint address = eaAddress;
            uint registers = instruction.Reg2;
            cpu.Cycles += System.Numerics.BitOperations.PopCount(registers & 0xFFFF) * (size << 1);
            bool load = (instruction.Form & 8) != 0;
            if (eaMode == 4)
            {
                for (int reg = 0; reg < 16; reg++)
                {
                    if ((registers & (1u << reg)) == 0)
                        continue;
                    address -= (uint)size;
                    int status = cpu.tlb.TLB_Write(address, size * 8, cpu.GPr[15 - reg].u32);
                    if (status < 0)
                        return status;
                }
                cpu.GPr[A0 + eaReg].u32 = address;
            }
            else
            {
                for (int reg = 0; reg < 16; reg++)
                {
                    if ((registers & (1u << reg)) == 0)
                        continue;
                    int status;
                    if (load)
                    {
                        status = cpu.tlb.TLB_Read(address, size * 8, out uint value);
                        if (status < 0)
                            return status;
                        cpu.GPr[reg].u32 = size == 2 ? unchecked((uint)(short)value) : value;
                    }
                    else
                    {
                        status = cpu.tlb.TLB_Write(address, size * 8, cpu.GPr[reg].u32);
                        if (status < 0)
                            return status;
                    }
                    address += (uint)size;
                }
                if (eaMode == 3)
                    cpu.GPr[A0 + eaReg].u32 = address;
            }
            return 0;
        }

        private static int _ASM_MOVEP(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            uint address = unchecked(cpu.GPr[A0 + instruction.Reg1].u32 + (uint)(short)instruction.Reg2);
            int count = (instruction.Form & 1) != 0 ? 4 : 2;
            uint value = cpu.GPr[instruction.Reg0].u32;
            if ((instruction.Form & 2) != 0)
            {
                for (int i = 0; i < count; i++)
                {
                    int result = cpu.tlb.TLB_Write(address + (uint)(i * 2), 8, value >> ((count - i - 1) * 8));
                    if (result < 0)
                        return result;
                }
            }
            else
            {
                uint data = 0;
                for (int i = 0; i < count; i++)
                {
                    int result = cpu.tlb.TLB_Read(address + (uint)(i * 2), 8, out uint part);
                    if (result < 0)
                        return result;
                    data = (data << 8) | part;
                }
                if (count == 2)
                    cpu.GPr[instruction.Reg0].u16 = (ushort)data;
                else
                    cpu.GPr[instruction.Reg0].u32 = data;
            }
            return 0;
        }

        private static int _ASM_ASL(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            bool memory = instruction.Form == 18;
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int dstEA = (int)(memory ? instruction.Reg0 : instruction.Reg0 & 7);
            int dstMode = dstEA >> 3;
            int dstReg = dstEA & 7;
            uint dstExt = instruction.Reg1;
            uint dstAddress = 0;
            int dstStep = size == 1 && dstReg == 7 ? 2 : size;
            switch (dstMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 3:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    cpu.GPr[A0 + dstReg].u32 += (uint)dstStep;
                    break;
                case 4:
                    cpu.GPr[A0 + dstReg].u32 -= (uint)dstStep;
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 5:
                    dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + (uint)(short)dstExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                        if ((dstExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + index + (uint)(sbyte)dstExt);
                        break;
                    }
                case 7:
                    switch (dstReg)
                    {
                        case 0:
                            dstAddress = unchecked((uint)(short)dstExt);
                            break;
                        case 1:
                            dstAddress = dstExt;
                            break;
                        case 2:
                            dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)dstExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                                if ((dstExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)dstExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint value;
            switch (dstMode)
            {
                case 0:
                    value = cpu.GPr[dstReg].u32;
                    break;
                case 1:
                    value = cpu.GPr[A0 + dstReg].u32;
                    break;
                default:
                    if (dstEA == 60)
                        value = dstExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(dstAddress, size * 8, out value);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            value &= mask;
            int count = memory ? 1 : (instruction.Form & 8) != 0 ? (int)(cpu.GPr[instruction.Reg1].u32 & 63) : instruction.Reg1 == 0 ? 8 : (int)instruction.Reg1;
            if (!memory)
                cpu.Cycles += count << 1;
            bool carry = false;
            bool overflow = false;
            bool extend = (*cpu.SR & X) != 0;
            for (int i = 0; i < count; i++)
            {
                bool previousSign = (value & sign) != 0;
                carry = previousSign;
                value = (value << 1) & mask;
                overflow |= previousSign != ((value & sign) != 0);
            }
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C)) |
                ((value & mask) == 0 ? Z : 0) |
                ((value & sign) != 0 ? N : 0));
            if (overflow)
                *cpu.SR |= V;
            if (carry)
                *cpu.SR |= C;
            if (count != 0)
                *cpu.SR = (ushort)((*cpu.SR & ~X) | (carry ? X : 0));
            switch (dstMode)
            {
                case 0:
                    cpu.GPr[dstReg].u32 = (cpu.GPr[dstReg].u32 & ~mask) | (value & mask);
                    break;
                case 1:
                    cpu.GPr[A0 + dstReg].u32 = value;
                    break;
                default:
                    int writeStatus = cpu.tlb.TLB_Write(dstAddress, size * 8, value);
                    if (writeStatus < 0)
                        return writeStatus;
                    break;
            }
            return 0;
        }

        private static int _ASM_ASR(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            bool memory = instruction.Form == 18;
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int dstEA = (int)(memory ? instruction.Reg0 : instruction.Reg0 & 7);
            int dstMode = dstEA >> 3;
            int dstReg = dstEA & 7;
            uint dstExt = instruction.Reg1;
            uint dstAddress = 0;
            int dstStep = size == 1 && dstReg == 7 ? 2 : size;
            switch (dstMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 3:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    cpu.GPr[A0 + dstReg].u32 += (uint)dstStep;
                    break;
                case 4:
                    cpu.GPr[A0 + dstReg].u32 -= (uint)dstStep;
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 5:
                    dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + (uint)(short)dstExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                        if ((dstExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + index + (uint)(sbyte)dstExt);
                        break;
                    }
                case 7:
                    switch (dstReg)
                    {
                        case 0:
                            dstAddress = unchecked((uint)(short)dstExt);
                            break;
                        case 1:
                            dstAddress = dstExt;
                            break;
                        case 2:
                            dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)dstExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                                if ((dstExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)dstExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint value;
            switch (dstMode)
            {
                case 0:
                    value = cpu.GPr[dstReg].u32;
                    break;
                case 1:
                    value = cpu.GPr[A0 + dstReg].u32;
                    break;
                default:
                    if (dstEA == 60)
                        value = dstExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(dstAddress, size * 8, out value);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            value &= mask;
            int count = memory ? 1 : (instruction.Form & 8) != 0 ? (int)(cpu.GPr[instruction.Reg1].u32 & 63) : instruction.Reg1 == 0 ? 8 : (int)instruction.Reg1;
            if (!memory)
                cpu.Cycles += count << 1;
            bool carry = false;
            bool overflow = false;
            bool extend = (*cpu.SR & X) != 0;
            for (int i = 0; i < count; i++)
            {
                bool previousSign = (value & sign) != 0;
                carry = (value & 1) != 0;
                value >>= 1;
                if (previousSign)
                    value |= sign;
            }
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C)) |
                ((value & mask) == 0 ? Z : 0) |
                ((value & sign) != 0 ? N : 0));
            if (overflow)
                *cpu.SR |= V;
            if (carry)
                *cpu.SR |= C;
            if (count != 0)
                *cpu.SR = (ushort)((*cpu.SR & ~X) | (carry ? X : 0));
            switch (dstMode)
            {
                case 0:
                    cpu.GPr[dstReg].u32 = (cpu.GPr[dstReg].u32 & ~mask) | (value & mask);
                    break;
                case 1:
                    cpu.GPr[A0 + dstReg].u32 = value;
                    break;
                default:
                    int writeStatus = cpu.tlb.TLB_Write(dstAddress, size * 8, value);
                    if (writeStatus < 0)
                        return writeStatus;
                    break;
            }
            return 0;
        }

        private static int _ASM_LSL(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            bool memory = instruction.Form == 18;
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int dstEA = (int)(memory ? instruction.Reg0 : instruction.Reg0 & 7);
            int dstMode = dstEA >> 3;
            int dstReg = dstEA & 7;
            uint dstExt = instruction.Reg1;
            uint dstAddress = 0;
            int dstStep = size == 1 && dstReg == 7 ? 2 : size;
            switch (dstMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 3:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    cpu.GPr[A0 + dstReg].u32 += (uint)dstStep;
                    break;
                case 4:
                    cpu.GPr[A0 + dstReg].u32 -= (uint)dstStep;
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 5:
                    dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + (uint)(short)dstExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                        if ((dstExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + index + (uint)(sbyte)dstExt);
                        break;
                    }
                case 7:
                    switch (dstReg)
                    {
                        case 0:
                            dstAddress = unchecked((uint)(short)dstExt);
                            break;
                        case 1:
                            dstAddress = dstExt;
                            break;
                        case 2:
                            dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)dstExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                                if ((dstExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)dstExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint value;
            switch (dstMode)
            {
                case 0:
                    value = cpu.GPr[dstReg].u32;
                    break;
                case 1:
                    value = cpu.GPr[A0 + dstReg].u32;
                    break;
                default:
                    if (dstEA == 60)
                        value = dstExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(dstAddress, size * 8, out value);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            value &= mask;
            int count = memory ? 1 : (instruction.Form & 8) != 0 ? (int)(cpu.GPr[instruction.Reg1].u32 & 63) : instruction.Reg1 == 0 ? 8 : (int)instruction.Reg1;
            if (!memory)
                cpu.Cycles += count << 1;
            bool carry = false;
            bool overflow = false;
            bool extend = (*cpu.SR & X) != 0;
            for (int i = 0; i < count; i++)
            {
                bool previousSign = (value & sign) != 0;
                carry = previousSign;
                value = (value << 1) & mask;
            }
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C)) |
                ((value & mask) == 0 ? Z : 0) |
                ((value & sign) != 0 ? N : 0));
            if (overflow)
                *cpu.SR |= V;
            if (carry)
                *cpu.SR |= C;
            if (count != 0)
                *cpu.SR = (ushort)((*cpu.SR & ~X) | (carry ? X : 0));
            switch (dstMode)
            {
                case 0:
                    cpu.GPr[dstReg].u32 = (cpu.GPr[dstReg].u32 & ~mask) | (value & mask);
                    break;
                case 1:
                    cpu.GPr[A0 + dstReg].u32 = value;
                    break;
                default:
                    int writeStatus = cpu.tlb.TLB_Write(dstAddress, size * 8, value);
                    if (writeStatus < 0)
                        return writeStatus;
                    break;
            }
            return 0;
        }

        private static int _ASM_LSR(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            bool memory = instruction.Form == 18;
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int dstEA = (int)(memory ? instruction.Reg0 : instruction.Reg0 & 7);
            int dstMode = dstEA >> 3;
            int dstReg = dstEA & 7;
            uint dstExt = instruction.Reg1;
            uint dstAddress = 0;
            int dstStep = size == 1 && dstReg == 7 ? 2 : size;
            switch (dstMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 3:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    cpu.GPr[A0 + dstReg].u32 += (uint)dstStep;
                    break;
                case 4:
                    cpu.GPr[A0 + dstReg].u32 -= (uint)dstStep;
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 5:
                    dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + (uint)(short)dstExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                        if ((dstExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + index + (uint)(sbyte)dstExt);
                        break;
                    }
                case 7:
                    switch (dstReg)
                    {
                        case 0:
                            dstAddress = unchecked((uint)(short)dstExt);
                            break;
                        case 1:
                            dstAddress = dstExt;
                            break;
                        case 2:
                            dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)dstExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                                if ((dstExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)dstExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint value;
            switch (dstMode)
            {
                case 0:
                    value = cpu.GPr[dstReg].u32;
                    break;
                case 1:
                    value = cpu.GPr[A0 + dstReg].u32;
                    break;
                default:
                    if (dstEA == 60)
                        value = dstExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(dstAddress, size * 8, out value);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            value &= mask;
            int count = memory ? 1 : (instruction.Form & 8) != 0 ? (int)(cpu.GPr[instruction.Reg1].u32 & 63) : instruction.Reg1 == 0 ? 8 : (int)instruction.Reg1;
            if (!memory)
                cpu.Cycles += count << 1;
            bool carry = false;
            bool overflow = false;
            bool extend = (*cpu.SR & X) != 0;
            for (int i = 0; i < count; i++)
            {
                bool previousSign = (value & sign) != 0;
                carry = (value & 1) != 0;
                value >>= 1;
            }
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C)) |
                ((value & mask) == 0 ? Z : 0) |
                ((value & sign) != 0 ? N : 0));
            if (overflow)
                *cpu.SR |= V;
            if (carry)
                *cpu.SR |= C;
            if (count != 0)
                *cpu.SR = (ushort)((*cpu.SR & ~X) | (carry ? X : 0));
            switch (dstMode)
            {
                case 0:
                    cpu.GPr[dstReg].u32 = (cpu.GPr[dstReg].u32 & ~mask) | (value & mask);
                    break;
                case 1:
                    cpu.GPr[A0 + dstReg].u32 = value;
                    break;
                default:
                    int writeStatus = cpu.tlb.TLB_Write(dstAddress, size * 8, value);
                    if (writeStatus < 0)
                        return writeStatus;
                    break;
            }
            return 0;
        }

        private static int _ASM_ROL(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            bool memory = instruction.Form == 18;
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int dstEA = (int)(memory ? instruction.Reg0 : instruction.Reg0 & 7);
            int dstMode = dstEA >> 3;
            int dstReg = dstEA & 7;
            uint dstExt = instruction.Reg1;
            uint dstAddress = 0;
            int dstStep = size == 1 && dstReg == 7 ? 2 : size;
            switch (dstMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 3:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    cpu.GPr[A0 + dstReg].u32 += (uint)dstStep;
                    break;
                case 4:
                    cpu.GPr[A0 + dstReg].u32 -= (uint)dstStep;
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 5:
                    dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + (uint)(short)dstExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                        if ((dstExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + index + (uint)(sbyte)dstExt);
                        break;
                    }
                case 7:
                    switch (dstReg)
                    {
                        case 0:
                            dstAddress = unchecked((uint)(short)dstExt);
                            break;
                        case 1:
                            dstAddress = dstExt;
                            break;
                        case 2:
                            dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)dstExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                                if ((dstExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)dstExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint value;
            switch (dstMode)
            {
                case 0:
                    value = cpu.GPr[dstReg].u32;
                    break;
                case 1:
                    value = cpu.GPr[A0 + dstReg].u32;
                    break;
                default:
                    if (dstEA == 60)
                        value = dstExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(dstAddress, size * 8, out value);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            value &= mask;
            int count = memory ? 1 : (instruction.Form & 8) != 0 ? (int)(cpu.GPr[instruction.Reg1].u32 & 63) : instruction.Reg1 == 0 ? 8 : (int)instruction.Reg1;
            if (!memory)
                cpu.Cycles += count << 1;
            bool carry = false;
            bool overflow = false;
            bool extend = (*cpu.SR & X) != 0;
            for (int i = 0; i < count; i++)
            {
                bool previousSign = (value & sign) != 0;
                carry = previousSign;
                value = (value << 1) & mask;
                if (carry)
                    value |= 1u;
            }
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C)) |
                ((value & mask) == 0 ? Z : 0) |
                ((value & sign) != 0 ? N : 0));
            if (overflow)
                *cpu.SR |= V;
            if (carry)
                *cpu.SR |= C;
            switch (dstMode)
            {
                case 0:
                    cpu.GPr[dstReg].u32 = (cpu.GPr[dstReg].u32 & ~mask) | (value & mask);
                    break;
                case 1:
                    cpu.GPr[A0 + dstReg].u32 = value;
                    break;
                default:
                    int writeStatus = cpu.tlb.TLB_Write(dstAddress, size * 8, value);
                    if (writeStatus < 0)
                        return writeStatus;
                    break;
            }
            return 0;
        }

        private static int _ASM_ROR(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            bool memory = instruction.Form == 18;
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int dstEA = (int)(memory ? instruction.Reg0 : instruction.Reg0 & 7);
            int dstMode = dstEA >> 3;
            int dstReg = dstEA & 7;
            uint dstExt = instruction.Reg1;
            uint dstAddress = 0;
            int dstStep = size == 1 && dstReg == 7 ? 2 : size;
            switch (dstMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 3:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    cpu.GPr[A0 + dstReg].u32 += (uint)dstStep;
                    break;
                case 4:
                    cpu.GPr[A0 + dstReg].u32 -= (uint)dstStep;
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 5:
                    dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + (uint)(short)dstExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                        if ((dstExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + index + (uint)(sbyte)dstExt);
                        break;
                    }
                case 7:
                    switch (dstReg)
                    {
                        case 0:
                            dstAddress = unchecked((uint)(short)dstExt);
                            break;
                        case 1:
                            dstAddress = dstExt;
                            break;
                        case 2:
                            dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)dstExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                                if ((dstExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)dstExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint value;
            switch (dstMode)
            {
                case 0:
                    value = cpu.GPr[dstReg].u32;
                    break;
                case 1:
                    value = cpu.GPr[A0 + dstReg].u32;
                    break;
                default:
                    if (dstEA == 60)
                        value = dstExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(dstAddress, size * 8, out value);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            value &= mask;
            int count = memory ? 1 : (instruction.Form & 8) != 0 ? (int)(cpu.GPr[instruction.Reg1].u32 & 63) : instruction.Reg1 == 0 ? 8 : (int)instruction.Reg1;
            if (!memory)
                cpu.Cycles += count << 1;
            bool carry = false;
            bool overflow = false;
            bool extend = (*cpu.SR & X) != 0;
            for (int i = 0; i < count; i++)
            {
                bool previousSign = (value & sign) != 0;
                carry = (value & 1) != 0;
                value >>= 1;
                if (carry)
                    value |= sign;
            }
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C)) |
                ((value & mask) == 0 ? Z : 0) |
                ((value & sign) != 0 ? N : 0));
            if (overflow)
                *cpu.SR |= V;
            if (carry)
                *cpu.SR |= C;
            switch (dstMode)
            {
                case 0:
                    cpu.GPr[dstReg].u32 = (cpu.GPr[dstReg].u32 & ~mask) | (value & mask);
                    break;
                case 1:
                    cpu.GPr[A0 + dstReg].u32 = value;
                    break;
                default:
                    int writeStatus = cpu.tlb.TLB_Write(dstAddress, size * 8, value);
                    if (writeStatus < 0)
                        return writeStatus;
                    break;
            }
            return 0;
        }

        private static int _ASM_ROXL(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            bool memory = instruction.Form == 18;
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int dstEA = (int)(memory ? instruction.Reg0 : instruction.Reg0 & 7);
            int dstMode = dstEA >> 3;
            int dstReg = dstEA & 7;
            uint dstExt = instruction.Reg1;
            uint dstAddress = 0;
            int dstStep = size == 1 && dstReg == 7 ? 2 : size;
            switch (dstMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 3:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    cpu.GPr[A0 + dstReg].u32 += (uint)dstStep;
                    break;
                case 4:
                    cpu.GPr[A0 + dstReg].u32 -= (uint)dstStep;
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 5:
                    dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + (uint)(short)dstExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                        if ((dstExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + index + (uint)(sbyte)dstExt);
                        break;
                    }
                case 7:
                    switch (dstReg)
                    {
                        case 0:
                            dstAddress = unchecked((uint)(short)dstExt);
                            break;
                        case 1:
                            dstAddress = dstExt;
                            break;
                        case 2:
                            dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)dstExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                                if ((dstExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)dstExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint value;
            switch (dstMode)
            {
                case 0:
                    value = cpu.GPr[dstReg].u32;
                    break;
                case 1:
                    value = cpu.GPr[A0 + dstReg].u32;
                    break;
                default:
                    if (dstEA == 60)
                        value = dstExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(dstAddress, size * 8, out value);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            value &= mask;
            int count = memory ? 1 : (instruction.Form & 8) != 0 ? (int)(cpu.GPr[instruction.Reg1].u32 & 63) : instruction.Reg1 == 0 ? 8 : (int)instruction.Reg1;
            if (!memory)
                cpu.Cycles += count << 1;
            bool carry = false;
            bool overflow = false;
            bool extend = (*cpu.SR & X) != 0;
            for (int i = 0; i < count; i++)
            {
                bool previousSign = (value & sign) != 0;
                carry = previousSign;
                value = (value << 1) & mask;
                if (extend)
                    value |= 1u;
                extend = carry;
            }
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C)) |
                ((value & mask) == 0 ? Z : 0) |
                ((value & sign) != 0 ? N : 0));
            if (overflow)
                *cpu.SR |= V;
            if (count == 0)
                carry = extend;
            if (carry)
                *cpu.SR |= C;
            if (count != 0)
                *cpu.SR = (ushort)((*cpu.SR & ~X) | (carry ? X : 0));
            switch (dstMode)
            {
                case 0:
                    cpu.GPr[dstReg].u32 = (cpu.GPr[dstReg].u32 & ~mask) | (value & mask);
                    break;
                case 1:
                    cpu.GPr[A0 + dstReg].u32 = value;
                    break;
                default:
                    int writeStatus = cpu.tlb.TLB_Write(dstAddress, size * 8, value);
                    if (writeStatus < 0)
                        return writeStatus;
                    break;
            }
            return 0;
        }

        private static int _ASM_ROXR(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            bool memory = instruction.Form == 18;
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int dstEA = (int)(memory ? instruction.Reg0 : instruction.Reg0 & 7);
            int dstMode = dstEA >> 3;
            int dstReg = dstEA & 7;
            uint dstExt = instruction.Reg1;
            uint dstAddress = 0;
            int dstStep = size == 1 && dstReg == 7 ? 2 : size;
            switch (dstMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 3:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    cpu.GPr[A0 + dstReg].u32 += (uint)dstStep;
                    break;
                case 4:
                    cpu.GPr[A0 + dstReg].u32 -= (uint)dstStep;
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 5:
                    dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + (uint)(short)dstExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                        if ((dstExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + index + (uint)(sbyte)dstExt);
                        break;
                    }
                case 7:
                    switch (dstReg)
                    {
                        case 0:
                            dstAddress = unchecked((uint)(short)dstExt);
                            break;
                        case 1:
                            dstAddress = dstExt;
                            break;
                        case 2:
                            dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)dstExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                                if ((dstExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)dstExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint value;
            switch (dstMode)
            {
                case 0:
                    value = cpu.GPr[dstReg].u32;
                    break;
                case 1:
                    value = cpu.GPr[A0 + dstReg].u32;
                    break;
                default:
                    if (dstEA == 60)
                        value = dstExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(dstAddress, size * 8, out value);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            value &= mask;
            int count = memory ? 1 : (instruction.Form & 8) != 0 ? (int)(cpu.GPr[instruction.Reg1].u32 & 63) : instruction.Reg1 == 0 ? 8 : (int)instruction.Reg1;
            if (!memory)
                cpu.Cycles += count << 1;
            bool carry = false;
            bool overflow = false;
            bool extend = (*cpu.SR & X) != 0;
            for (int i = 0; i < count; i++)
            {
                bool previousSign = (value & sign) != 0;
                carry = (value & 1) != 0;
                value >>= 1;
                if (extend)
                    value |= sign;
                extend = carry;
            }
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C)) |
                ((value & mask) == 0 ? Z : 0) |
                ((value & sign) != 0 ? N : 0));
            if (overflow)
                *cpu.SR |= V;
            if (count == 0)
                carry = extend;
            if (carry)
                *cpu.SR |= C;
            if (count != 0)
                *cpu.SR = (ushort)((*cpu.SR & ~X) | (carry ? X : 0));
            switch (dstMode)
            {
                case 0:
                    cpu.GPr[dstReg].u32 = (cpu.GPr[dstReg].u32 & ~mask) | (value & mask);
                    break;
                case 1:
                    cpu.GPr[A0 + dstReg].u32 = value;
                    break;
                default:
                    int writeStatus = cpu.tlb.TLB_Write(dstAddress, size * 8, value);
                    if (writeStatus < 0)
                        return writeStatus;
                    break;
            }
            return 0;
        }

        private static int _ASM_ADDX(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            bool memory = (instruction.Form & 8) != 0;
            int src = (int)instruction.Reg0;
            int dst = (int)instruction.Reg1;
            uint a;
            uint b;
            uint dstAddress = 0;
            if (memory)
            {
                int srcStep = size == 1 && src == 7 ? 2 : size;
                int dstStep = size == 1 && dst == 7 ? 2 : size;
                cpu.GPr[A0 + src].u32 -= (uint)srcStep;
                int result = cpu.tlb.TLB_Read(cpu.GPr[A0 + src].u32, size * 8, out b);
                if (result < 0)
                    return result;
                cpu.GPr[A0 + dst].u32 -= (uint)dstStep;
                dstAddress = cpu.GPr[A0 + dst].u32;
                result = cpu.tlb.TLB_Read(dstAddress, size * 8, out a);
                if (result < 0)
                    return result;
            }
            else
            {
                a = cpu.GPr[dst].u32;
                b = cpu.GPr[src].u32;
            }
            a &= mask;
            b &= mask;
            uint extend = (*cpu.SR & X) != 0 ? 1u : 0u;
            uint value = unchecked(a + b + extend) & mask;
            bool carryOut = (ulong)a + b + extend > mask;
            bool overflow = (~(a ^ b) & (a ^ value) & sign) != 0;
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C | X)) |
                (((value & mask) == 0 && (*cpu.SR & Z) != 0) ? Z : 0) |
                ((value & sign) != 0 ? N : 0) |
                (overflow ? V : 0) |
                (carryOut ? (C | X) : 0));
            if (memory)
                return cpu.tlb.TLB_Write(dstAddress, size * 8, value);
            cpu.GPr[dst].u32 = (cpu.GPr[dst].u32 & ~mask) | value;
            return 0;
        }

        private static int _ASM_SUBX(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            bool memory = (instruction.Form & 8) != 0;
            int src = (int)instruction.Reg0;
            int dst = (int)instruction.Reg1;
            uint a;
            uint b;
            uint dstAddress = 0;
            if (memory)
            {
                int srcStep = size == 1 && src == 7 ? 2 : size;
                int dstStep = size == 1 && dst == 7 ? 2 : size;
                cpu.GPr[A0 + src].u32 -= (uint)srcStep;
                int result = cpu.tlb.TLB_Read(cpu.GPr[A0 + src].u32, size * 8, out b);
                if (result < 0)
                    return result;
                cpu.GPr[A0 + dst].u32 -= (uint)dstStep;
                dstAddress = cpu.GPr[A0 + dst].u32;
                result = cpu.tlb.TLB_Read(dstAddress, size * 8, out a);
                if (result < 0)
                    return result;
            }
            else
            {
                a = cpu.GPr[dst].u32;
                b = cpu.GPr[src].u32;
            }
            a &= mask;
            b &= mask;
            uint extend = (*cpu.SR & X) != 0 ? 1u : 0u;
            uint value = unchecked(a - b - extend) & mask;
            bool carryOut = (ulong)a < (ulong)b + extend;
            bool overflow = ((a ^ b) & (a ^ value) & sign) != 0;
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C | X)) |
                (((value & mask) == 0 && (*cpu.SR & Z) != 0) ? Z : 0) |
                ((value & sign) != 0 ? N : 0) |
                (overflow ? V : 0) |
                (carryOut ? (C | X) : 0));
            if (memory)
                return cpu.tlb.TLB_Write(dstAddress, size * 8, value);
            cpu.GPr[dst].u32 = (cpu.GPr[dst].u32 & ~mask) | value;
            return 0;
        }

        private static int _ASM_CMPM(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            bool memory = true;
            int src = (int)instruction.Reg0;
            int dst = (int)instruction.Reg1;
            uint a;
            uint b;
            uint dstAddress = 0;
            if (memory)
            {
                int srcStep = size == 1 && src == 7 ? 2 : size;
                int dstStep = size == 1 && dst == 7 ? 2 : size;
                int result = cpu.tlb.TLB_Read(cpu.GPr[A0 + src].u32, size * 8, out b);
                if (result < 0)
                    return result;
                cpu.GPr[A0 + src].u32 += (uint)srcStep;
                dstAddress = cpu.GPr[A0 + dst].u32;
                result = cpu.tlb.TLB_Read(dstAddress, size * 8, out a);
                if (result < 0)
                    return result;
                cpu.GPr[A0 + dst].u32 += (uint)dstStep;
            }
            else
            {
                a = cpu.GPr[dst].u32;
                b = cpu.GPr[src].u32;
            }
            a &= mask;
            b &= mask;
            uint extend = 0u;
            uint value = unchecked(a - b - extend) & mask;
            bool carryOut = (ulong)a < (ulong)b + extend;
            bool overflow = ((a ^ b) & (a ^ value) & sign) != 0;
            *cpu.SR = (ushort)((*cpu.SR & ~(N | Z | V | C)) |
                (((value & mask) == 0) ? Z : 0) |
                ((value & sign) != 0 ? N : 0) |
                (overflow ? V : 0) |
                (carryOut ? C : 0));
            return 0;
        }

        private static int _ASM_ABCD(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            bool memory = instruction.Form != 0;
            int src = (int)instruction.Reg0;
            int dst = (int)instruction.Reg1;
            int a;
            int b;
            uint dstAddress = 0;
            if (memory)
            {
                cpu.GPr[A0 + src].u32 -= src == 7 ? 2u : 1u;
                int result = cpu.tlb.TLB_Read(cpu.GPr[A0 + src].u32, 8, out uint source);
                if (result < 0)
                    return result;
                cpu.GPr[A0 + dst].u32 -= dst == 7 ? 2u : 1u;
                dstAddress = cpu.GPr[A0 + dst].u32;
                result = cpu.tlb.TLB_Read(dstAddress, 8, out uint destination);
                if (result < 0)
                    return result;
                a = (int)destination;
                b = (int)source;
            }
            else
            {
                a = cpu.GPr[dst].u8;
                b = cpu.GPr[src].u8;
            }
            int extend = (*cpu.SR & X) != 0 ? 1 : 0;
            int value = a + b + extend;
            if ((a & 15) + (b & 15) + extend > 9)
                value += 6;
            bool carry = value > 0x99;
            if (carry)
                value += 0x60;
            *cpu.SR = (ushort)((*cpu.SR & ~(C | X)) | (carry ? C | X : 0));
            if ((value & 255) != 0)
                *cpu.SR &= unchecked((ushort)~Z);
            if (memory)
                return cpu.tlb.TLB_Write(dstAddress, 8, (uint)value);
            cpu.GPr[dst].u8 = (byte)value;
            return 0;
        }

        private static int _ASM_SBCD(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            bool memory = instruction.Form != 0;
            int src = (int)instruction.Reg0;
            int dst = (int)instruction.Reg1;
            int a;
            int b;
            uint dstAddress = 0;
            if (memory)
            {
                cpu.GPr[A0 + src].u32 -= src == 7 ? 2u : 1u;
                int result = cpu.tlb.TLB_Read(cpu.GPr[A0 + src].u32, 8, out uint source);
                if (result < 0)
                    return result;
                cpu.GPr[A0 + dst].u32 -= dst == 7 ? 2u : 1u;
                dstAddress = cpu.GPr[A0 + dst].u32;
                result = cpu.tlb.TLB_Read(dstAddress, 8, out uint destination);
                if (result < 0)
                    return result;
                a = (int)destination;
                b = (int)source;
            }
            else
            {
                a = cpu.GPr[dst].u8;
                b = cpu.GPr[src].u8;
            }
            int extend = (*cpu.SR & X) != 0 ? 1 : 0;
            int value = a - b - extend;
            if ((a & 15) - (b & 15) - extend < 0)
                value -= 6;
            bool carry = a - b - extend < 0;
            if (carry)
                value -= 0x60;
            *cpu.SR = (ushort)((*cpu.SR & ~(C | X)) | (carry ? C | X : 0));
            if ((value & 255) != 0)
                *cpu.SR &= unchecked((ushort)~Z);
            if (memory)
                return cpu.tlb.TLB_Write(dstAddress, 8, (uint)value);
            cpu.GPr[dst].u8 = (byte)value;
            return 0;
        }

        private static int _ASM_NBCD(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int dstEA = (int)(instruction.Reg0);
            int dstMode = dstEA >> 3;
            int dstReg = dstEA & 7;
            uint dstExt = instruction.Reg1;
            uint dstAddress = 0;
            int dstStep = size == 1 && dstReg == 7 ? 2 : size;
            switch (dstMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 3:
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    cpu.GPr[A0 + dstReg].u32 += (uint)dstStep;
                    break;
                case 4:
                    cpu.GPr[A0 + dstReg].u32 -= (uint)dstStep;
                    dstAddress = cpu.GPr[A0 + dstReg].u32;
                    break;
                case 5:
                    dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + (uint)(short)dstExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                        if ((dstExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        dstAddress = unchecked(cpu.GPr[A0 + dstReg].u32 + index + (uint)(sbyte)dstExt);
                        break;
                    }
                case 7:
                    switch (dstReg)
                    {
                        case 0:
                            dstAddress = unchecked((uint)(short)dstExt);
                            break;
                        case 1:
                            dstAddress = dstExt;
                            break;
                        case 2:
                            dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)dstExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[dstExt >> 12 & 15].u32;
                                if ((dstExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                dstAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)dstExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint source;
            switch (dstMode)
            {
                case 0:
                    source = cpu.GPr[dstReg].u32;
                    break;
                case 1:
                    source = cpu.GPr[A0 + dstReg].u32;
                    break;
                default:
                    if (dstEA == 60)
                        source = dstExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(dstAddress, size * 8, out source);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            source &= mask;
            int a = 0;
            int b = (int)source;
            int extend = (*cpu.SR & X) != 0 ? 1 : 0;
            int value = a - b - extend;
            if ((a & 15) - (b & 15) - extend < 0)
                value -= 6;
            bool carry = a - b - extend < 0;
            if (carry)
                value -= 0x60;
            *cpu.SR = (ushort)((*cpu.SR & ~(C | X)) | (carry ? C | X : 0));
            if ((value & 255) != 0)
                *cpu.SR &= unchecked((ushort)~Z);
            switch (dstMode)
            {
                case 0:
                    cpu.GPr[dstReg].u32 = (cpu.GPr[dstReg].u32 & ~mask) | ((uint)value & mask);
                    break;
                case 1:
                    cpu.GPr[A0 + dstReg].u32 = (uint)value;
                    break;
                default:
                    int writeStatus = cpu.tlb.TLB_Write(dstAddress, size * 8, (uint)value);
                    if (writeStatus < 0)
                        return writeStatus;
                    break;
            }
            return 0;
        }

        private static int _ASM_CHK(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int size = instruction.Form & 7;
            uint mask = size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint sign = 1u << (size * 8 - 1);
            int srcEA = (int)(instruction.Reg0);
            int srcMode = srcEA >> 3;
            int srcReg = srcEA & 7;
            uint srcExt = instruction.Reg1;
            uint srcAddress = 0;
            int srcStep = size == 1 && srcReg == 7 ? 2 : size;
            switch (srcMode)
            {
                case 0:
                case 1:
                    break;
                case 2:
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    break;
                case 3:
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    cpu.GPr[A0 + srcReg].u32 += (uint)srcStep;
                    break;
                case 4:
                    cpu.GPr[A0 + srcReg].u32 -= (uint)srcStep;
                    srcAddress = cpu.GPr[A0 + srcReg].u32;
                    break;
                case 5:
                    srcAddress = unchecked(cpu.GPr[A0 + srcReg].u32 + (uint)(short)srcExt);
                    break;
                case 6:
                    {
                        uint index = cpu.GPr[srcExt >> 12 & 15].u32;
                        if ((srcExt & 0x0800) == 0)
                            index = unchecked((uint)(short)index);
                        srcAddress = unchecked(cpu.GPr[A0 + srcReg].u32 + index + (uint)(sbyte)srcExt);
                        break;
                    }
                case 7:
                    switch (srcReg)
                    {
                        case 0:
                            srcAddress = unchecked((uint)(short)srcExt);
                            break;
                        case 1:
                            srcAddress = srcExt;
                            break;
                        case 2:
                            srcAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + (uint)(short)srcExt);
                            break;
                        case 3:
                            {
                                uint index = cpu.GPr[srcExt >> 12 & 15].u32;
                                if ((srcExt & 0x0800) == 0)
                                    index = unchecked((uint)(short)index);
                                srcAddress = unchecked(cpu.runState->Address - instruction.Width + 2u + index + (uint)(sbyte)srcExt);
                                break;
                            }
                        case 4:
                            break;
                        default:
                            return -1;
                    }
                    break;
                default:
                    return -1;
            }
            uint bound;
            switch (srcMode)
            {
                case 0:
                    bound = cpu.GPr[srcReg].u32;
                    break;
                case 1:
                    bound = cpu.GPr[A0 + srcReg].u32;
                    break;
                default:
                    if (srcEA == 60)
                        bound = srcExt;
                    else
                    {
                        int status = cpu.tlb.TLB_Read(srcAddress, size * 8, out bound);
                        if (status < 0)
                            return status;
                    }
                    break;
            }
            bound &= mask;
            short value = cpu.GPr[instruction.Reg2].s16;
            if (value < 0)
            {
                *cpu.SR |= N;
                return cpu.EnterException(6, cpu.runState->Address, 0);
            }
            if (value > (short)bound)
            {
                *cpu.SR &= unchecked((ushort)~N);
                return cpu.EnterException(6, cpu.runState->Address, 0);
            }
            return 0;
        }

        private static int _ASM_LINK(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            cpu.GPr[A7].u32 -= 4;
            int stackStatus = cpu.tlb.TLB_Write(cpu.GPr[A7].u32, 32, cpu.GPr[A0 + instruction.Reg0].u32);
            if (stackStatus < 0)
                return stackStatus;
            cpu.GPr[A0 + instruction.Reg0].u32 = cpu.GPr[A7].u32;
            cpu.GPr[A7].u32 = unchecked(cpu.GPr[A7].u32 + (uint)(short)instruction.Reg1);
            return 0;
        }

        private static int _ASM_UNLK(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            cpu.GPr[A7].u32 = cpu.GPr[A0 + instruction.Reg0].u32;
            int stackStatus = cpu.tlb.TLB_Read(cpu.GPr[A7].u32, 32, out uint value);
            if (stackStatus < 0)
                return stackStatus;
            cpu.GPr[A7].u32 += 4;
            cpu.GPr[A0 + instruction.Reg0].u32 = value;
            return 0;
        }

        private static int _ASM_RTS(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int stackStatus = cpu.tlb.TLB_Read(cpu.GPr[A7].u32, 32, out uint address);
            if (stackStatus < 0)
                return stackStatus;
            cpu.GPr[A7].u32 += 4;
            cpu.runState->Address = address;
            return 0;
        }

        private static int _ASM_RTE(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            if ((*cpu.SR & S) == 0)
                return cpu.EnterException(8, cpu.runState->Address - instruction.Width, 0);
            int status = cpu.tlb.TLB_Read(cpu.GPr[A7].u32, 16, out uint sr);
            if (status < 0)
                return status;
            cpu.GPr[A7].u32 += 2;
            int stackStatus = cpu.tlb.TLB_Read(cpu.GPr[A7].u32, 32, out uint address);
            if (stackStatus < 0)
                return stackStatus;
            cpu.GPr[A7].u32 += 4;
            cpu.SetStatus((ushort)sr);
            cpu.runState->Address = address;
            return 0;
        }

        private static int _ASM_RTR(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            int status = cpu.tlb.TLB_Read(cpu.GPr[A7].u32, 16, out uint sr);
            if (status < 0)
                return status;
            cpu.GPr[A7].u32 += 2;
            int stackStatus = cpu.tlb.TLB_Read(cpu.GPr[A7].u32, 32, out uint address);
            if (stackStatus < 0)
                return stackStatus;
            cpu.GPr[A7].u32 += 4;
            *cpu.SR = (ushort)((*cpu.SR & 0xFFE0) | (sr & 31));
            cpu.runState->Address = address;
            return 0;
        }

        private static int _ASM_STOP(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            if ((*cpu.SR & S) == 0)
                return cpu.EnterException(8, cpu.runState->Address - instruction.Width, 0);
            cpu.SetStatus((ushort)instruction.Reg0);
            cpu.Stopped = true;
            return 0;
        }

        private static int _ASM_RESET(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            if ((*cpu.SR & S) == 0)
                return cpu.EnterException(8, cpu.runState->Address - instruction.Width, 0);
            // The external RESET pulse reaches the cartridge port, not the internal Genesis devices.
            cpu.tlb.ResetCartridgeMapper();
            return 0;
        }

        private static int _ASM_NOP(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            return 0;
        }

        private static int _ASM_TRAP(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            return cpu.EnterException(32 + (int)instruction.Reg0, cpu.runState->Address, 0);
        }

        private static int _ASM_TRAPV(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            if ((*cpu.SR & V) != 0)
                return cpu.EnterException(7, cpu.runState->Address, 0);
            return 0;
        }

        private static int _ASM_ILLEGAL(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            return cpu.EnterException(4, cpu.runState->Address - instruction.Width, 0);
        }

        private static int _ASM_LINEA(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            return cpu.EnterException(10, cpu.runState->Address - instruction.Width, 0);
        }

        private static int _ASM_LINEF(M68000 cpu, ref ISA.ICacheEntry instruction)
        {
            return cpu.EnterException(11, cpu.runState->Address - instruction.Width, 0);
        }
    }
}
