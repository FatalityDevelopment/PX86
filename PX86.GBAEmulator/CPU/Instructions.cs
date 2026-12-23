using System.Numerics;
using System.Runtime.CompilerServices;

namespace PX86.GBAEmulator.CPU
{
    public unsafe partial class CPU
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private uint BarrelShift(uint value, int type, int amount, bool register, ref bool carry)
        {
            if (register && amount == 0)
                return value;
            switch (type)
            {
                case 0:
                    if (amount == 0)
                        return value;
                    carry = amount <= 32 && ((value >> (32 - amount)) & 1) != 0;
                    return amount < 32 ? value << amount : 0;
                case 1:
                    if (!register && amount == 0)
                        amount = 32;
                    carry = amount <= 32 && ((value >> (amount - 1)) & 1) != 0;
                    return amount < 32 ? value >> amount : 0;
                case 2:
                    if (!register && amount == 0)
                        amount = 32;
                    carry = ((value >> Math.Min(amount - 1, 31)) & 1) != 0;
                    return (uint)((int)value >> Math.Min(amount, 31));
                default:
                    if (!register && amount == 0)
                    {
                        uint result = (value >> 1) | (carry ? 0x80000000u : 0);
                        carry = (value & 1) != 0;
                        return result;
                    }
                    value = BitOperations.RotateRight(value, amount & 31);
                    carry = (value & N) != 0;
                    return value;
            }
        }

        private static int _ASM_ADC(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint first = cpu.GPr[instruction.Rn].u32;
            bool carry = (*cpu.CPSR & C) != 0;
            bool flags = instruction.Mode != 0 || (instruction.Raw32 & 0x00100000) != 0;
            uint second;

            if (instruction.Mode == 0)
            {
                uint raw = instruction.Raw32;
                if ((raw & 0x02000000) != 0)
                {
                    int rotation = (int)((raw >> 8) & 15) * 2;
                    second = BitOperations.RotateRight(raw & 255, rotation);
                    if (rotation != 0)
                        carry = (second & N) != 0;
                }
                else
                {
                    bool registerShift = (raw & 16) != 0;
                    uint operand = cpu.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        cpu.runState->Count++;
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(cpu.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = cpu.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                first = cpu.GPr[instruction.Rd].u32;
                second = cpu.GPr[instruction.Rn].u32;
            }

            uint carryIn = (*cpu.CPSR & C) != 0 ? 1u : 0u;
            uint result = first + second + carryIn;
            if (flags && instruction.Rd != PC)
            {
                ulong sum = (ulong)(first) + (second) + carryIn;
                *cpu.CPSR = (*cpu.CPSR & ~(N | Z | C | V)) | (result & N)
                                | (result == 0 ? Z : 0) | (sum > uint.MaxValue ? C : 0)
                                | (((~((first) ^ (second)) & ((first) ^ result)) >> 3) & V);
            }
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && cpu.SPSR != null)
                    cpu.SetStatus(*cpu.SPSR);
                    cpu.runState->Address = (result) & ((*cpu.CPSR & T) != 0 ? ~1u : ~3u);
                    cpu.runState->Sequential = false;
                    cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, false);
                    cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, true);
                    int firmwareResult = cpu.DispatchFirmwareBranch(cpu.GPr[PC].u32 - (instruction.Mode == 0 ? 8u : 4u));
                    if (firmwareResult < 0)
                        return firmwareResult;
            }
            else
            {
                cpu.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_ADD(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint first = cpu.GPr[instruction.Rn].u32;
            bool carry = (*cpu.CPSR & C) != 0;
            bool flags = instruction.Mode != 0 || (instruction.Raw32 & 0x00100000) != 0;
            uint second;

            if (instruction.Mode == 0)
            {
                uint raw = instruction.Raw32;
                if ((raw & 0x02000000) != 0)
                {
                    int rotation = (int)((raw >> 8) & 15) * 2;
                    second = BitOperations.RotateRight(raw & 255, rotation);
                    if (rotation != 0)
                        carry = (second & N) != 0;
                }
                else
                {
                    bool registerShift = (raw & 16) != 0;
                    uint operand = cpu.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        cpu.runState->Count++;
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(cpu.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = cpu.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                switch (instruction.Format)
                {
                    case 18: // ADD register / 3-bit immediate
                    second = (instruction.Flags & 2) != 0 ? instruction.Immediate : cpu.GPr[instruction.Rm].u32;
                    break;
                    case 27: // ADD 8-bit immediate
                    first = cpu.GPr[instruction.Rd].u32;
                    second = instruction.Immediate;
                    break;
                    case 25: // High-register ADD does not update CPSR
                    first = cpu.GPr[instruction.Rd].u32;
                    second = cpu.GPr[instruction.Rn].u32;
                    flags = false;
                    break;
                    case 16: // ADD PC-relative
                    first = cpu.GPr[PC].u32 & ~3u;
                    second = instruction.Immediate;
                    flags = false;
                    break;
                    case 17: // ADD SP-relative
                    first = cpu.GPr[SP].u32;
                    second = instruction.Immediate;
                    flags = false;
                    break;
                    case 32: // ADD SP, immediate
                    first = cpu.GPr[SP].u32;
                    second = instruction.Immediate;
                    flags = false;
                    break;
                    default:
                    first = cpu.GPr[instruction.Rn].u32;
                    second = cpu.GPr[instruction.Rm].u32;
                    break;
                }
            }

            uint result = first + second;
            if (flags && instruction.Rd != PC)
            {
                ulong sum = (ulong)(first) + (second) + 0u;
                *cpu.CPSR = (*cpu.CPSR & ~(N | Z | C | V)) | (result & N)
                                | (result == 0 ? Z : 0) | (sum > uint.MaxValue ? C : 0)
                                | (((~((first) ^ (second)) & ((first) ^ result)) >> 3) & V);
            }
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && cpu.SPSR != null)
                    cpu.SetStatus(*cpu.SPSR);
                    cpu.runState->Address = (result) & ((*cpu.CPSR & T) != 0 ? ~1u : ~3u);
                    cpu.runState->Sequential = false;
                    cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, false);
                    cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, true);
                    int firmwareResult = cpu.DispatchFirmwareBranch(cpu.GPr[PC].u32 - (instruction.Mode == 0 ? 8u : 4u));
                    if (firmwareResult < 0)
                        return firmwareResult;
            }
            else
            {
                cpu.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_AND(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint first = cpu.GPr[instruction.Rn].u32;
            bool carry = (*cpu.CPSR & C) != 0;
            bool flags = instruction.Mode != 0 || (instruction.Raw32 & 0x00100000) != 0;
            uint second;

            if (instruction.Mode == 0)
            {
                uint raw = instruction.Raw32;
                if ((raw & 0x02000000) != 0)
                {
                    int rotation = (int)((raw >> 8) & 15) * 2;
                    second = BitOperations.RotateRight(raw & 255, rotation);
                    if (rotation != 0)
                        carry = (second & N) != 0;
                }
                else
                {
                    bool registerShift = (raw & 16) != 0;
                    uint operand = cpu.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        cpu.runState->Count++;
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(cpu.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = cpu.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                first = cpu.GPr[instruction.Rd].u32;
                second = cpu.GPr[instruction.Rn].u32;
            }

            uint result = first & second;
            if (flags && instruction.Rd != PC)
                *cpu.CPSR = (*cpu.CPSR & ~(N | Z | C)) | (result & N)
                            | (result == 0 ? Z : 0) | (carry ? C : 0);
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && cpu.SPSR != null)
                    cpu.SetStatus(*cpu.SPSR);
                    cpu.runState->Address = (result) & ((*cpu.CPSR & T) != 0 ? ~1u : ~3u);
                    cpu.runState->Sequential = false;
                    cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, false);
                    cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, true);
                    int firmwareResult = cpu.DispatchFirmwareBranch(cpu.GPr[PC].u32 - (instruction.Mode == 0 ? 8u : 4u));
                    if (firmwareResult < 0)
                        return firmwareResult;
            }
            else
            {
                cpu.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_ASR(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            bool carry = (*cpu.CPSR & C) != 0;
            bool registerShift = instruction.Format == 19;
            uint value = cpu.GPr[registerShift ? instruction.Rd : instruction.Rn].u32;
            int amount = registerShift ? (int)(cpu.GPr[instruction.Rn].u32 & 255) : (int)instruction.Immediate;

            uint result = cpu.BarrelShift(value, 2, amount, registerShift, ref carry);
            if (registerShift)
                cpu.runState->Count++;

            *cpu.CPSR = (*cpu.CPSR & ~(N | Z | C)) | (result & N)
                            | (result == 0 ? Z : 0) | (carry ? C : 0);
            cpu.GPr[instruction.Rd].u32 = result;
            return 0;
        }

        private static int _ASM_B(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            if (instruction.Mode == 0)
            {
                cpu.runState->Address = (cpu.GPr[PC].u32 + (uint)((int)(instruction.AddressOffset << 8) >> 6)) & ((*cpu.CPSR & T) != 0 ? ~1u : ~3u);
                cpu.runState->Sequential = false;
                cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, false);
                cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, true);
                int firmwareResult = cpu.DispatchFirmwareBranch(cpu.GPr[PC].u32 - (instruction.Mode == 0 ? 8u : 4u));
                if (firmwareResult < 0)
                    return firmwareResult;
            }
            else
            {
                bool execute = true;
                if (instruction.Format == 21)
                {
                    uint status = *cpu.CPSR;
                    execute = instruction.Condition switch
                    {
                        0 => (status & Z) != 0,
                        1 => (status & Z) == 0,
                        2 => (status & C) != 0,
                        3 => (status & C) == 0,
                        4 => (status & N) != 0,
                        5 => (status & N) == 0,
                        6 => (status & V) != 0,
                        7 => (status & V) == 0,
                        8 => (status & C) != 0 && (status & Z) == 0,
                        9 => (status & C) == 0 || (status & Z) != 0,
                        10 => ((status & N) != 0) == ((status & V) != 0),
                        11 => ((status & N) != 0) != ((status & V) != 0),
                        12 => (status & Z) == 0 && (((status & N) != 0) == ((status & V) != 0)),
                        13 => (status & Z) != 0 || (((status & N) != 0) != ((status & V) != 0)),
                        14 => true,
                        _ => false
                    };
                }

                if (execute)
                {
                    cpu.runState->Address = (cpu.GPr[PC].u32 + instruction.Immediate) & ((*cpu.CPSR & T) != 0 ? ~1u : ~3u);
                    cpu.runState->Sequential = false;
                    cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, false);
                    cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, true);
                    int firmwareResult = cpu.DispatchFirmwareBranch(cpu.GPr[PC].u32 - (instruction.Mode == 0 ? 8u : 4u));
                    if (firmwareResult < 0)
                        return firmwareResult;
                }
            }
            return 0;
        }

        private static int _ASM_BIC(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint first = cpu.GPr[instruction.Rn].u32;
            bool carry = (*cpu.CPSR & C) != 0;
            bool flags = instruction.Mode != 0 || (instruction.Raw32 & 0x00100000) != 0;
            uint second;

            if (instruction.Mode == 0)
            {
                uint raw = instruction.Raw32;
                if ((raw & 0x02000000) != 0)
                {
                    int rotation = (int)((raw >> 8) & 15) * 2;
                    second = BitOperations.RotateRight(raw & 255, rotation);
                    if (rotation != 0)
                        carry = (second & N) != 0;
                }
                else
                {
                    bool registerShift = (raw & 16) != 0;
                    uint operand = cpu.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        cpu.runState->Count++;
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(cpu.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = cpu.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                first = cpu.GPr[instruction.Rd].u32;
                second = cpu.GPr[instruction.Rn].u32;
            }

            uint result = first & ~second;
            if (flags && instruction.Rd != PC)
                *cpu.CPSR = (*cpu.CPSR & ~(N | Z | C)) | (result & N)
                            | (result == 0 ? Z : 0) | (carry ? C : 0);
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && cpu.SPSR != null)
                    cpu.SetStatus(*cpu.SPSR);
                    cpu.runState->Address = (result) & ((*cpu.CPSR & T) != 0 ? ~1u : ~3u);
                    cpu.runState->Sequential = false;
                    cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, false);
                    cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, true);
                    int firmwareResult = cpu.DispatchFirmwareBranch(cpu.GPr[PC].u32 - (instruction.Mode == 0 ? 8u : 4u));
                    if (firmwareResult < 0)
                        return firmwareResult;
            }
            else
            {
                cpu.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_BL(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            if (instruction.Mode == 0)
            {
                cpu.GPr[LR].u32 = cpu.runState->Address;
                cpu.runState->Address = (cpu.GPr[PC].u32 + (uint)((int)(instruction.AddressOffset << 8) >> 6)) & ((*cpu.CPSR & T) != 0 ? ~1u : ~3u);
                cpu.runState->Sequential = false;
                cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, false);
                cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, true);
                int firmwareResult = cpu.DispatchFirmwareBranch(cpu.GPr[PC].u32 - (instruction.Mode == 0 ? 8u : 4u));
                if (firmwareResult < 0)
                    return firmwareResult;
            }
            else if (instruction.Format == 22)
            {
                cpu.GPr[LR].u32 = cpu.GPr[PC].u32 + instruction.Immediate;
            }
            else
            {
                uint branchTarget = cpu.GPr[LR].u32 + instruction.Immediate;
                cpu.GPr[LR].u32 = cpu.runState->Address | 1;
                cpu.runState->Address = branchTarget & ((*cpu.CPSR & T) != 0 ? ~1u : ~3u);
                cpu.runState->Sequential = false;
                int branchWidth = (*cpu.CPSR & T) != 0 ? 16 : 32;
                cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, branchWidth, false);
                cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, branchWidth, true);
                int firmwareResult = cpu.DispatchFirmwareBranch(cpu.GPr[PC].u32 - (instruction.Mode == 0 ? 8u : 4u));
                if (firmwareResult < 0)
                    return firmwareResult;
            }
            return 0;
        }

        private static int _ASM_BX(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint target = cpu.GPr[instruction.Mode == 0 ? instruction.Rm : instruction.Rn].u32;
            *cpu.CPSR = (*cpu.CPSR & ~T) | ((target & 1) != 0 ? T : 0);
            cpu.runState->Address = (target) & ((*cpu.CPSR & T) != 0 ? ~1u : ~3u);
            cpu.runState->Sequential = false;
            cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, false);
            cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, true);
            int firmwareResult = cpu.DispatchFirmwareBranch(cpu.GPr[PC].u32 - (instruction.Mode == 0 ? 8u : 4u));
            if (firmwareResult < 0)
                return firmwareResult;
            return 0;
        }

        private static int _ASM_CMN(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint first = cpu.GPr[instruction.Rn].u32;
            bool carry = (*cpu.CPSR & C) != 0;
            uint second;

            if (instruction.Mode == 0)
            {
                uint raw = instruction.Raw32;
                if ((raw & 0x02000000) != 0)
                {
                    int rotation = (int)((raw >> 8) & 15) * 2;
                    second = BitOperations.RotateRight(raw & 255, rotation);
                    if (rotation != 0)
                        carry = (second & N) != 0;
                }
                else
                {
                    bool registerShift = (raw & 16) != 0;
                    uint operand = cpu.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        cpu.runState->Count++;
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(cpu.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = cpu.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                first = cpu.GPr[instruction.Rd].u32;
                second = cpu.GPr[instruction.Rn].u32;
            }

            uint result = first + second;
            ulong sum = (ulong)(first) + (second) + 0u;
            *cpu.CPSR = (*cpu.CPSR & ~(N | Z | C | V)) | (result & N)
                            | (result == 0 ? Z : 0) | (sum > uint.MaxValue ? C : 0)
                            | (((~((first) ^ (second)) & ((first) ^ result)) >> 3) & V);
            return 0;
        }

        private static int _ASM_CMP(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint first = cpu.GPr[instruction.Rn].u32;
            bool carry = (*cpu.CPSR & C) != 0;
            uint second;

            if (instruction.Mode == 0)
            {
                uint raw = instruction.Raw32;
                if ((raw & 0x02000000) != 0)
                {
                    int rotation = (int)((raw >> 8) & 15) * 2;
                    second = BitOperations.RotateRight(raw & 255, rotation);
                    if (rotation != 0)
                        carry = (second & N) != 0;
                }
                else
                {
                    bool registerShift = (raw & 16) != 0;
                    uint operand = cpu.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        cpu.runState->Count++;
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(cpu.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = cpu.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                first = cpu.GPr[instruction.Rd].u32;
                second = instruction.Format == 27 ? instruction.Immediate : cpu.GPr[instruction.Rn].u32;
            }

            uint result = first - second;
            ulong sum = (ulong)(first) + (~second) + 1u;
            *cpu.CPSR = (*cpu.CPSR & ~(N | Z | C | V)) | (result & N)
                            | (result == 0 ? Z : 0) | (sum > uint.MaxValue ? C : 0)
                            | (((~((first) ^ (~second)) & ((first) ^ result)) >> 3) & V);
            return 0;
        }

        private static int _ASM_EOR(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint first = cpu.GPr[instruction.Rn].u32;
            bool carry = (*cpu.CPSR & C) != 0;
            bool flags = instruction.Mode != 0 || (instruction.Raw32 & 0x00100000) != 0;
            uint second;

            if (instruction.Mode == 0)
            {
                uint raw = instruction.Raw32;
                if ((raw & 0x02000000) != 0)
                {
                    int rotation = (int)((raw >> 8) & 15) * 2;
                    second = BitOperations.RotateRight(raw & 255, rotation);
                    if (rotation != 0)
                        carry = (second & N) != 0;
                }
                else
                {
                    bool registerShift = (raw & 16) != 0;
                    uint operand = cpu.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        cpu.runState->Count++;
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(cpu.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = cpu.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                first = cpu.GPr[instruction.Rd].u32;
                second = cpu.GPr[instruction.Rn].u32;
            }

            uint result = first ^ second;
            if (flags && instruction.Rd != PC)
                *cpu.CPSR = (*cpu.CPSR & ~(N | Z | C)) | (result & N)
                            | (result == 0 ? Z : 0) | (carry ? C : 0);
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && cpu.SPSR != null)
                    cpu.SetStatus(*cpu.SPSR);
                    cpu.runState->Address = (result) & ((*cpu.CPSR & T) != 0 ? ~1u : ~3u);
                    cpu.runState->Sequential = false;
                    cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, false);
                    cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, true);
                    int firmwareResult = cpu.DispatchFirmwareBranch(cpu.GPr[PC].u32 - (instruction.Mode == 0 ? 8u : 4u));
                    if (firmwareResult < 0)
                        return firmwareResult;
            }
            else
            {
                cpu.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_LDM(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            int baseRegister = instruction.Rn;
            uint registers = instruction.RegList;
            int count = BitOperations.PopCount(registers);
            if (count == 0)
            {
                registers = 0x8000;
                count = 16;
            }

            bool ascending = instruction.Mode != 0 || (instruction.Raw32 & 0x00800000) != 0;
            bool before = instruction.Mode == 0 && (instruction.Raw32 & 0x01000000) != 0;
            bool writeback = instruction.Mode != 0 || (instruction.Raw32 & 0x00200000) != 0;
            bool userRegisters = instruction.Mode == 0 && (instruction.Raw32 & 0x00400000) != 0 && (registers & 0x8000) == 0;
            uint original = cpu.GPr[baseRegister].u32;
            uint updated = ascending ? original + (uint)(count * 4) : original - (uint)(count * 4);
            uint address = ascending ? original + (before ? 4u : 0) : updated + (before ? 0 : 4u);
            uint loadedPC = 0;
            bool first = true;
            int bank = (*cpu.CPSR & 31) switch
            {
                0x11 => 1, 0x12 => 2, 0x13 => 3, 0x17 => 4, 0x1B => 5, _ => 0
            };

            for (int register = 0; register < 16; register++)
            {
                if ((registers & (1u << register)) == 0)
                    continue;

                cpu.bus.Read_CPU(cpu, address & ~3u, DATA, 32, !first);
                uint value = cpu.GPr[DATA].u32;
                if (register == PC)
                    loadedPC = value;
                else if (userRegisters && (register == SP || register == LR) && bank != 0)
                    cpu.banked[register - SP] = value;
                else if (userRegisters && register >= 8 && register <= 12 && bank == 1)
                    cpu.banked[18 + register - 8] = value;
                else
                    cpu.GPr[register].u32 = value;

                first = false;
                address += 4;
            }

            if (writeback && (registers & (1u << baseRegister)) == 0)
                cpu.GPr[baseRegister].u32 = updated;
            cpu.runState->Count++;
            if ((registers & 0x8000) != 0)
            {
                if (instruction.Mode == 0 && (instruction.Raw32 & 0x00400000) != 0 && cpu.SPSR != null)
                    cpu.SetStatus(*cpu.SPSR);
                    cpu.runState->Address = (loadedPC) & ((*cpu.CPSR & T) != 0 ? ~1u : ~3u);
                    cpu.runState->Sequential = false;
                    cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, false);
                    cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, true);
                    int firmwareResult = cpu.DispatchFirmwareBranch(cpu.GPr[PC].u32 - (instruction.Mode == 0 ? 8u : 4u));
                    if (firmwareResult < 0)
                        return firmwareResult;
            }
            cpu.runState->Sequential = false;
            return 0;
        }

        private static int _ASM_LDR(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint raw = instruction.Raw32;
            uint address = cpu.GPr[instruction.Rn].u32;
            uint updated = address;
            bool writeback = false;

            if (instruction.Mode != 0)
            {
                if (instruction.Format == 29)
                    address &= ~3u;
                address += instruction.Format == 30 ? cpu.GPr[instruction.Rm].u32 : instruction.Immediate;
            }
            else
            {
                uint offset;
                if (instruction.Index is ARM7TDMI.OpIndexes.ASM_LDRH or ARM7TDMI.OpIndexes.ASM_LDRSH or ARM7TDMI.OpIndexes.ASM_LDRSB or ARM7TDMI.OpIndexes.ASM_STRH)
                {
                    offset = (raw & 0x400000) != 0
                                    ? ((raw >> 4) & 0xf0) | (raw & 15)
                                    : cpu.GPr[instruction.Rm].u32;
                }
                else if ((raw & 0x2000000) == 0)
                {
                    offset = instruction.Immediate;
                }
                else
                {
                    bool carry = (*cpu.CPSR & C) != 0;
                    offset = cpu.BarrelShift(cpu.GPr[instruction.Rm].u32, (int)((raw >> 5) & 3), instruction.Shift, false, ref carry);
                }

                updated = (raw & 0x800000) != 0 ? address + offset : address - offset;
                writeback = (raw & 0x1000000) == 0 || (raw & 0x200000) != 0;
                if ((raw & 0x1000000) != 0)
                    address = updated;
            }
            cpu.bus.Read_CPU(cpu, address, DATA, 32);
            uint value = cpu.GPr[DATA].u32;
            cpu.runState->Count++;
            if (writeback)
                cpu.GPr[instruction.Rn].u32 = updated;
            if (instruction.Rd == PC)
            {
                cpu.runState->Address = (value) & ((*cpu.CPSR & T) != 0 ? ~1u : ~3u);
                cpu.runState->Sequential = false;
                cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, false);
                cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, true);
                int firmwareResult = cpu.DispatchFirmwareBranch(cpu.GPr[PC].u32 - (instruction.Mode == 0 ? 8u : 4u));
                if (firmwareResult < 0)
                    return firmwareResult;
            }
            else
                cpu.GPr[instruction.Rd].u32 = value;
            cpu.runState->Sequential = false;
            return 0;
        }

        private static int _ASM_LDRB(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint raw = instruction.Raw32;
            uint address = cpu.GPr[instruction.Rn].u32;
            uint updated = address;
            bool writeback = false;

            if (instruction.Mode != 0)
            {
                if (instruction.Format == 29)
                    address &= ~3u;
                address += instruction.Format == 30 ? cpu.GPr[instruction.Rm].u32 : instruction.Immediate;
            }
            else
            {
                uint offset;
                if (instruction.Index is ARM7TDMI.OpIndexes.ASM_LDRH or ARM7TDMI.OpIndexes.ASM_LDRSH or ARM7TDMI.OpIndexes.ASM_LDRSB or ARM7TDMI.OpIndexes.ASM_STRH)
                {
                    offset = (raw & 0x400000) != 0
                                    ? ((raw >> 4) & 0xf0) | (raw & 15)
                                    : cpu.GPr[instruction.Rm].u32;
                }
                else if ((raw & 0x2000000) == 0)
                {
                    offset = instruction.Immediate;
                }
                else
                {
                    bool carry = (*cpu.CPSR & C) != 0;
                    offset = cpu.BarrelShift(cpu.GPr[instruction.Rm].u32, (int)((raw >> 5) & 3), instruction.Shift, false, ref carry);
                }

                updated = (raw & 0x800000) != 0 ? address + offset : address - offset;
                writeback = (raw & 0x1000000) == 0 || (raw & 0x200000) != 0;
                if ((raw & 0x1000000) != 0)
                    address = updated;
            }
            cpu.bus.Read_CPU(cpu, address, DATA, 8);
            uint value = cpu.GPr[DATA].u32;
            cpu.runState->Count++;
            if (writeback)
                cpu.GPr[instruction.Rn].u32 = updated;
            if (instruction.Rd == PC)
            {
                cpu.runState->Address = (value) & ((*cpu.CPSR & T) != 0 ? ~1u : ~3u);
                cpu.runState->Sequential = false;
                cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, false);
                cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, true);
                int firmwareResult = cpu.DispatchFirmwareBranch(cpu.GPr[PC].u32 - (instruction.Mode == 0 ? 8u : 4u));
                if (firmwareResult < 0)
                    return firmwareResult;
            }
            else
                cpu.GPr[instruction.Rd].u32 = value;
            cpu.runState->Sequential = false;
            return 0;
        }

        private static int _ASM_LDRH(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint raw = instruction.Raw32;
            uint address = cpu.GPr[instruction.Rn].u32;
            uint updated = address;
            bool writeback = false;

            if (instruction.Mode != 0)
            {
                if (instruction.Format == 29)
                    address &= ~3u;
                address += instruction.Format == 30 ? cpu.GPr[instruction.Rm].u32 : instruction.Immediate;
            }
            else
            {
                uint offset;
                if (instruction.Index is ARM7TDMI.OpIndexes.ASM_LDRH or ARM7TDMI.OpIndexes.ASM_LDRSH or ARM7TDMI.OpIndexes.ASM_LDRSB or ARM7TDMI.OpIndexes.ASM_STRH)
                {
                    offset = (raw & 0x400000) != 0
                                    ? ((raw >> 4) & 0xf0) | (raw & 15)
                                    : cpu.GPr[instruction.Rm].u32;
                }
                else if ((raw & 0x2000000) == 0)
                {
                    offset = instruction.Immediate;
                }
                else
                {
                    bool carry = (*cpu.CPSR & C) != 0;
                    offset = cpu.BarrelShift(cpu.GPr[instruction.Rm].u32, (int)((raw >> 5) & 3), instruction.Shift, false, ref carry);
                }

                updated = (raw & 0x800000) != 0 ? address + offset : address - offset;
                writeback = (raw & 0x1000000) == 0 || (raw & 0x200000) != 0;
                if ((raw & 0x1000000) != 0)
                    address = updated;
            }
            cpu.bus.Read_CPU(cpu, address, DATA, 16);
            uint value = cpu.GPr[DATA].u32;
            cpu.runState->Count++;
            if (writeback)
                cpu.GPr[instruction.Rn].u32 = updated;
            if (instruction.Rd == PC)
            {
                cpu.runState->Address = (value) & ((*cpu.CPSR & T) != 0 ? ~1u : ~3u);
                cpu.runState->Sequential = false;
                cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, false);
                cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, true);
                int firmwareResult = cpu.DispatchFirmwareBranch(cpu.GPr[PC].u32 - (instruction.Mode == 0 ? 8u : 4u));
                if (firmwareResult < 0)
                    return firmwareResult;
            }
            else
                cpu.GPr[instruction.Rd].u32 = value;
            cpu.runState->Sequential = false;
            return 0;
        }

        private static int _ASM_LDRSB(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint raw = instruction.Raw32;
            uint address = cpu.GPr[instruction.Rn].u32;
            uint updated = address;
            bool writeback = false;

            if (instruction.Mode != 0)
            {
                if (instruction.Format == 29)
                    address &= ~3u;
                address += instruction.Format == 30 ? cpu.GPr[instruction.Rm].u32 : instruction.Immediate;
            }
            else
            {
                uint offset;
                if (instruction.Index is ARM7TDMI.OpIndexes.ASM_LDRH or ARM7TDMI.OpIndexes.ASM_LDRSH or ARM7TDMI.OpIndexes.ASM_LDRSB or ARM7TDMI.OpIndexes.ASM_STRH)
                {
                    offset = (raw & 0x400000) != 0
                                    ? ((raw >> 4) & 0xf0) | (raw & 15)
                                    : cpu.GPr[instruction.Rm].u32;
                }
                else if ((raw & 0x2000000) == 0)
                {
                    offset = instruction.Immediate;
                }
                else
                {
                    bool carry = (*cpu.CPSR & C) != 0;
                    offset = cpu.BarrelShift(cpu.GPr[instruction.Rm].u32, (int)((raw >> 5) & 3), instruction.Shift, false, ref carry);
                }

                updated = (raw & 0x800000) != 0 ? address + offset : address - offset;
                writeback = (raw & 0x1000000) == 0 || (raw & 0x200000) != 0;
                if ((raw & 0x1000000) != 0)
                    address = updated;
            }
            cpu.bus.Read_CPU(cpu, address, DATA, 8);
            uint value = cpu.GPr[DATA].u32;
            value = (uint)(int)(sbyte)value;
            cpu.runState->Count++;
            if (writeback)
                cpu.GPr[instruction.Rn].u32 = updated;
            if (instruction.Rd == PC)
            {
                cpu.runState->Address = (value) & ((*cpu.CPSR & T) != 0 ? ~1u : ~3u);
                cpu.runState->Sequential = false;
                cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, false);
                cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, true);
                int firmwareResult = cpu.DispatchFirmwareBranch(cpu.GPr[PC].u32 - (instruction.Mode == 0 ? 8u : 4u));
                if (firmwareResult < 0)
                    return firmwareResult;
            }
            else
                cpu.GPr[instruction.Rd].u32 = value;
            cpu.runState->Sequential = false;
            return 0;
        }

        private static int _ASM_LDRSH(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint raw = instruction.Raw32;
            uint address = cpu.GPr[instruction.Rn].u32;
            uint updated = address;
            bool writeback = false;

            if (instruction.Mode != 0)
            {
                if (instruction.Format == 29)
                    address &= ~3u;
                address += instruction.Format == 30 ? cpu.GPr[instruction.Rm].u32 : instruction.Immediate;
            }
            else
            {
                uint offset;
                if (instruction.Index is ARM7TDMI.OpIndexes.ASM_LDRH or ARM7TDMI.OpIndexes.ASM_LDRSH or ARM7TDMI.OpIndexes.ASM_LDRSB or ARM7TDMI.OpIndexes.ASM_STRH)
                {
                    offset = (raw & 0x400000) != 0
                                    ? ((raw >> 4) & 0xf0) | (raw & 15)
                                    : cpu.GPr[instruction.Rm].u32;
                }
                else if ((raw & 0x2000000) == 0)
                {
                    offset = instruction.Immediate;
                }
                else
                {
                    bool carry = (*cpu.CPSR & C) != 0;
                    offset = cpu.BarrelShift(cpu.GPr[instruction.Rm].u32, (int)((raw >> 5) & 3), instruction.Shift, false, ref carry);
                }

                updated = (raw & 0x800000) != 0 ? address + offset : address - offset;
                writeback = (raw & 0x1000000) == 0 || (raw & 0x200000) != 0;
                if ((raw & 0x1000000) != 0)
                    address = updated;
            }
            // An unaligned signed halfword load reads and sign-extends the addressed byte.
            bool unaligned = (address & 1) != 0;
            cpu.bus.Read_CPU(cpu, address, DATA, unaligned ? 8 : 16);
            uint value = unaligned
                            ? (uint)(int)(sbyte)cpu.GPr[DATA].u32
                            : (uint)(int)(short)cpu.GPr[DATA].u32;
            cpu.runState->Count++;
            if (writeback)
                cpu.GPr[instruction.Rn].u32 = updated;
            if (instruction.Rd == PC)
            {
                cpu.runState->Address = (value) & ((*cpu.CPSR & T) != 0 ? ~1u : ~3u);
                cpu.runState->Sequential = false;
                cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, false);
                cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, true);
                int firmwareResult = cpu.DispatchFirmwareBranch(cpu.GPr[PC].u32 - (instruction.Mode == 0 ? 8u : 4u));
                if (firmwareResult < 0)
                    return firmwareResult;
            }
            else
                cpu.GPr[instruction.Rd].u32 = value;
            cpu.runState->Sequential = false;
            return 0;
        }

        private static int _ASM_LSL(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            bool carry = (*cpu.CPSR & C) != 0;
            bool registerShift = instruction.Format == 19;
            uint value = cpu.GPr[registerShift ? instruction.Rd : instruction.Rn].u32;
            int amount = registerShift ? (int)(cpu.GPr[instruction.Rn].u32 & 255) : (int)instruction.Immediate;

            uint result = cpu.BarrelShift(value, 0, amount, registerShift, ref carry);
            if (registerShift)
                cpu.runState->Count++;

            *cpu.CPSR = (*cpu.CPSR & ~(N | Z | C)) | (result & N)
                            | (result == 0 ? Z : 0) | (carry ? C : 0);
            cpu.GPr[instruction.Rd].u32 = result;
            return 0;
        }

        private static int _ASM_LSR(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            bool carry = (*cpu.CPSR & C) != 0;
            bool registerShift = instruction.Format == 19;
            uint value = cpu.GPr[registerShift ? instruction.Rd : instruction.Rn].u32;
            int amount = registerShift ? (int)(cpu.GPr[instruction.Rn].u32 & 255) : (int)instruction.Immediate;

            uint result = cpu.BarrelShift(value, 1, amount, registerShift, ref carry);
            if (registerShift)
                cpu.runState->Count++;

            *cpu.CPSR = (*cpu.CPSR & ~(N | Z | C)) | (result & N)
                            | (result == 0 ? Z : 0) | (carry ? C : 0);
            cpu.GPr[instruction.Rd].u32 = result;
            return 0;
        }

        private static int _ASM_MLA(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint b = cpu.GPr[instruction.Rs].u32;
            uint result = cpu.GPr[instruction.Rm].u32 * b + cpu.GPr[instruction.Rd].u32;

            int multiplyCycles = ((b & 0xffffff00) == 0 || (b & 0xffffff00) == 0xffffff00) ? 1
                            : ((b & 0xffff0000) == 0 || (b & 0xffff0000) == 0xffff0000) ? 2
                            : ((b & 0xff000000) == 0 || (b & 0xff000000) == 0xff000000) ? 3 : 4;
            cpu.runState->Count += multiplyCycles + 1;
            cpu.GPr[instruction.Rn].u32 = result;
            if ((instruction.Raw32 & 0x100000) != 0)
                *cpu.CPSR = (*cpu.CPSR & ~(N | Z)) | (result & N) | (result == 0 ? Z : 0);

            return 0;
        }

        private static int _ASM_MOV(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            bool carry = (*cpu.CPSR & C) != 0;
            bool flags = instruction.Mode != 0 || (instruction.Raw32 & 0x00100000) != 0;
            uint second;

            if (instruction.Mode == 0)
            {
                uint raw = instruction.Raw32;
                if ((raw & 0x02000000) != 0)
                {
                    int rotation = (int)((raw >> 8) & 15) * 2;
                    second = BitOperations.RotateRight(raw & 255, rotation);
                    if (rotation != 0)
                        carry = (second & N) != 0;
                }
                else
                {
                    bool registerShift = (raw & 16) != 0;
                    uint operand = cpu.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        cpu.runState->Count++;
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(cpu.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = cpu.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
            }
            else
            {
                second = instruction.Format == 27 ? instruction.Immediate : cpu.GPr[instruction.Rn].u32;
                flags = instruction.Format != 25;
            }

            uint result = second;
            if (flags && instruction.Rd != PC)
                *cpu.CPSR = (*cpu.CPSR & ~(N | Z | C)) | (result & N)
                            | (result == 0 ? Z : 0) | (carry ? C : 0);
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && cpu.SPSR != null)
                    cpu.SetStatus(*cpu.SPSR);
                    cpu.runState->Address = (result) & ((*cpu.CPSR & T) != 0 ? ~1u : ~3u);
                    cpu.runState->Sequential = false;
                    cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, false);
                    cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, true);
                    int firmwareResult = cpu.DispatchFirmwareBranch(cpu.GPr[PC].u32 - (instruction.Mode == 0 ? 8u : 4u));
                    if (firmwareResult < 0)
                        return firmwareResult;
            }
            else
            {
                cpu.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_MRS(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            cpu.GPr[instruction.Rd].u32 = (instruction.Raw32 & 0x400000) != 0 && cpu.SPSR != null
                            ? *cpu.SPSR : *cpu.CPSR;
            return 0;
        }

        private static int _ASM_MSR(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint raw = instruction.Raw32;
            uint value = (raw & 0x2000000) != 0
                            ? BitOperations.RotateRight(raw & 255, (int)((raw >> 8) & 15) * 2)
                            : cpu.GPr[instruction.Rm].u32;
            uint mask = ((raw & 0x80000) != 0 ? 0xf0000000u : 0)
                            | ((raw & 0x10000) != 0 ? 0xdfu : 0);

            if ((raw & 0x400000) != 0)
            {
                // Only the CPSR's T bit is out of reach: a nested interrupt's handler puts back
                // the interrupted code's Thumb state here.
                if ((raw & 0x10000) != 0)
                    mask |= T;
                if (cpu.SPSR != null)
                    *cpu.SPSR = (*cpu.SPSR & ~mask) | (value & mask);
            }
            else
            {
                if ((*cpu.CPSR & 31) == 0x10)
                    mask &= 0xf0000000;

                cpu.SetStatus((*cpu.CPSR & ~mask) | (value & mask));
            }
            return 0;
        }

        private static int _ASM_MUL(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint a = cpu.GPr[instruction.Mode == 0 ? instruction.Rm : instruction.Rd].u32;
            uint b = cpu.GPr[instruction.Mode == 0 ? instruction.Rs : instruction.Rn].u32;
            uint result = a * b;

            int multiplyCycles = ((b & 0xffffff00) == 0 || (b & 0xffffff00) == 0xffffff00) ? 1
                            : ((b & 0xffff0000) == 0 || (b & 0xffff0000) == 0xffff0000) ? 2
                            : ((b & 0xff000000) == 0 || (b & 0xff000000) == 0xff000000) ? 3 : 4;
            cpu.runState->Count += multiplyCycles;
            cpu.GPr[instruction.Mode == 0 ? instruction.Rn : instruction.Rd].u32 = result;
            if (instruction.Mode != 0 || (instruction.Raw32 & 0x100000) != 0)
                *cpu.CPSR = (*cpu.CPSR & ~(N | Z)) | (result & N) | (result == 0 ? Z : 0);

            return 0;
        }

        private static int _ASM_MVN(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            bool carry = (*cpu.CPSR & C) != 0;
            bool flags = instruction.Mode != 0 || (instruction.Raw32 & 0x00100000) != 0;
            uint second;

            if (instruction.Mode == 0)
            {
                uint raw = instruction.Raw32;
                if ((raw & 0x02000000) != 0)
                {
                    int rotation = (int)((raw >> 8) & 15) * 2;
                    second = BitOperations.RotateRight(raw & 255, rotation);
                    if (rotation != 0)
                        carry = (second & N) != 0;
                }
                else
                {
                    bool registerShift = (raw & 16) != 0;
                    uint operand = cpu.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        cpu.runState->Count++;
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(cpu.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = cpu.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
            }
            else
            {
                second = cpu.GPr[instruction.Rn].u32;
            }

            uint result = ~second;
            if (flags && instruction.Rd != PC)
                *cpu.CPSR = (*cpu.CPSR & ~(N | Z | C)) | (result & N)
                            | (result == 0 ? Z : 0) | (carry ? C : 0);
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && cpu.SPSR != null)
                    cpu.SetStatus(*cpu.SPSR);
                    cpu.runState->Address = (result) & ((*cpu.CPSR & T) != 0 ? ~1u : ~3u);
                    cpu.runState->Sequential = false;
                    cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, false);
                    cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, true);
                    int firmwareResult = cpu.DispatchFirmwareBranch(cpu.GPr[PC].u32 - (instruction.Mode == 0 ? 8u : 4u));
                    if (firmwareResult < 0)
                        return firmwareResult;
            }
            else
            {
                cpu.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_NEG(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            bool carry = (*cpu.CPSR & C) != 0;
            bool flags = instruction.Mode != 0 || (instruction.Raw32 & 0x00100000) != 0;
            uint second;

            if (instruction.Mode == 0)
            {
                uint raw = instruction.Raw32;
                if ((raw & 0x02000000) != 0)
                {
                    int rotation = (int)((raw >> 8) & 15) * 2;
                    second = BitOperations.RotateRight(raw & 255, rotation);
                    if (rotation != 0)
                        carry = (second & N) != 0;
                }
                else
                {
                    bool registerShift = (raw & 16) != 0;
                    uint operand = cpu.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        cpu.runState->Count++;
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(cpu.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = cpu.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
            }
            else
            {
                second = cpu.GPr[instruction.Rn].u32;
            }

            uint result = 0u - second;
            if (flags && instruction.Rd != PC)
            {
                ulong sum = (ulong)(0u) + (~second) + 1u;
                *cpu.CPSR = (*cpu.CPSR & ~(N | Z | C | V)) | (result & N)
                                | (result == 0 ? Z : 0) | (sum > uint.MaxValue ? C : 0)
                                | (((~((0u) ^ (~second)) & ((0u) ^ result)) >> 3) & V);
            }
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && cpu.SPSR != null)
                    cpu.SetStatus(*cpu.SPSR);
                    cpu.runState->Address = (result) & ((*cpu.CPSR & T) != 0 ? ~1u : ~3u);
                    cpu.runState->Sequential = false;
                    cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, false);
                    cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, true);
                    int firmwareResult = cpu.DispatchFirmwareBranch(cpu.GPr[PC].u32 - (instruction.Mode == 0 ? 8u : 4u));
                    if (firmwareResult < 0)
                        return firmwareResult;
            }
            else
            {
                cpu.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_ORR(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint first = cpu.GPr[instruction.Rn].u32;
            bool carry = (*cpu.CPSR & C) != 0;
            bool flags = instruction.Mode != 0 || (instruction.Raw32 & 0x00100000) != 0;
            uint second;

            if (instruction.Mode == 0)
            {
                uint raw = instruction.Raw32;
                if ((raw & 0x02000000) != 0)
                {
                    int rotation = (int)((raw >> 8) & 15) * 2;
                    second = BitOperations.RotateRight(raw & 255, rotation);
                    if (rotation != 0)
                        carry = (second & N) != 0;
                }
                else
                {
                    bool registerShift = (raw & 16) != 0;
                    uint operand = cpu.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        cpu.runState->Count++;
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(cpu.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = cpu.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                first = cpu.GPr[instruction.Rd].u32;
                second = cpu.GPr[instruction.Rn].u32;
            }

            uint result = first | second;
            if (flags && instruction.Rd != PC)
                *cpu.CPSR = (*cpu.CPSR & ~(N | Z | C)) | (result & N)
                            | (result == 0 ? Z : 0) | (carry ? C : 0);
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && cpu.SPSR != null)
                    cpu.SetStatus(*cpu.SPSR);
                    cpu.runState->Address = (result) & ((*cpu.CPSR & T) != 0 ? ~1u : ~3u);
                    cpu.runState->Sequential = false;
                    cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, false);
                    cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, true);
                    int firmwareResult = cpu.DispatchFirmwareBranch(cpu.GPr[PC].u32 - (instruction.Mode == 0 ? 8u : 4u));
                    if (firmwareResult < 0)
                        return firmwareResult;
            }
            else
            {
                cpu.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_POP(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint registers = instruction.RegList;
            uint address = cpu.GPr[SP].u32;
            int count = BitOperations.PopCount(registers);
            uint loadedPC = 0;
            bool first = true;

            for (int register = 0; register < 16; register++)
            {
                if ((registers & (1u << register)) == 0)
                    continue;

                cpu.bus.Read_CPU(cpu, address & ~3u, DATA, 32, !first);
                if (register == PC)
                    loadedPC = cpu.GPr[DATA].u32;
                else
                    cpu.GPr[register].u32 = cpu.GPr[DATA].u32;
                address += 4;
                first = false;
            }

            cpu.GPr[SP].u32 += (uint)(count * 4);
            cpu.runState->Count++;
            if ((registers & 0x8000) != 0)
            {
                cpu.runState->Address = (loadedPC) & ((*cpu.CPSR & T) != 0 ? ~1u : ~3u);
                cpu.runState->Sequential = false;
                cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, false);
                cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, true);
                int firmwareResult = cpu.DispatchFirmwareBranch(cpu.GPr[PC].u32 - (instruction.Mode == 0 ? 8u : 4u));
                if (firmwareResult < 0)
                    return firmwareResult;
            }
            cpu.runState->Sequential = false;
            return 0;
        }

        private static int _ASM_PUSH(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint registers = instruction.RegList;
            uint count = (uint)BitOperations.PopCount(registers);
            uint address = cpu.GPr[SP].u32 - count * 4;
            cpu.GPr[SP].u32 = address;
            bool first = true;

            for (int register = 0; register < 16; register++)
            {
                if ((registers & (1u << register)) == 0)
                    continue;

                cpu.GPr[DATA].u32 = cpu.GPr[register].u32;
                cpu.bus.Write_CPU(cpu, address & ~3u, DATA, 32, !first);
                address += 4;
                first = false;
            }

            cpu.runState->Sequential = false;
            return 0;
        }

        private static int _ASM_ROR(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            bool carry = (*cpu.CPSR & C) != 0;
            bool registerShift = instruction.Format == 19;
            uint value = cpu.GPr[registerShift ? instruction.Rd : instruction.Rn].u32;
            int amount = registerShift ? (int)(cpu.GPr[instruction.Rn].u32 & 255) : (int)instruction.Immediate;

            uint result = cpu.BarrelShift(value, 3, amount, registerShift, ref carry);
            if (registerShift)
                cpu.runState->Count++;

            *cpu.CPSR = (*cpu.CPSR & ~(N | Z | C)) | (result & N)
                            | (result == 0 ? Z : 0) | (carry ? C : 0);
            cpu.GPr[instruction.Rd].u32 = result;
            return 0;
        }

        private static int _ASM_RSB(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint first = cpu.GPr[instruction.Rn].u32;
            bool carry = (*cpu.CPSR & C) != 0;
            bool flags = instruction.Mode != 0 || (instruction.Raw32 & 0x00100000) != 0;
            uint second;

            if (instruction.Mode == 0)
            {
                uint raw = instruction.Raw32;
                if ((raw & 0x02000000) != 0)
                {
                    int rotation = (int)((raw >> 8) & 15) * 2;
                    second = BitOperations.RotateRight(raw & 255, rotation);
                    if (rotation != 0)
                        carry = (second & N) != 0;
                }
                else
                {
                    bool registerShift = (raw & 16) != 0;
                    uint operand = cpu.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        cpu.runState->Count++;
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(cpu.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = cpu.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                first = cpu.GPr[instruction.Rd].u32;
                second = cpu.GPr[instruction.Rn].u32;
            }

            uint result = second - first;
            if (flags && instruction.Rd != PC)
            {
                ulong sum = (ulong)(second) + (~first) + 1u;
                *cpu.CPSR = (*cpu.CPSR & ~(N | Z | C | V)) | (result & N)
                                | (result == 0 ? Z : 0) | (sum > uint.MaxValue ? C : 0)
                                | (((~((second) ^ (~first)) & ((second) ^ result)) >> 3) & V);
            }
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && cpu.SPSR != null)
                    cpu.SetStatus(*cpu.SPSR);
                    cpu.runState->Address = (result) & ((*cpu.CPSR & T) != 0 ? ~1u : ~3u);
                    cpu.runState->Sequential = false;
                    cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, false);
                    cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, true);
                    int firmwareResult = cpu.DispatchFirmwareBranch(cpu.GPr[PC].u32 - (instruction.Mode == 0 ? 8u : 4u));
                    if (firmwareResult < 0)
                        return firmwareResult;
            }
            else
            {
                cpu.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_RSC(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint first = cpu.GPr[instruction.Rn].u32;
            bool carry = (*cpu.CPSR & C) != 0;
            bool flags = instruction.Mode != 0 || (instruction.Raw32 & 0x00100000) != 0;
            uint second;

            if (instruction.Mode == 0)
            {
                uint raw = instruction.Raw32;
                if ((raw & 0x02000000) != 0)
                {
                    int rotation = (int)((raw >> 8) & 15) * 2;
                    second = BitOperations.RotateRight(raw & 255, rotation);
                    if (rotation != 0)
                        carry = (second & N) != 0;
                }
                else
                {
                    bool registerShift = (raw & 16) != 0;
                    uint operand = cpu.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        cpu.runState->Count++;
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(cpu.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = cpu.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                first = cpu.GPr[instruction.Rd].u32;
                second = cpu.GPr[instruction.Rn].u32;
            }

            uint carryIn = (*cpu.CPSR & C) != 0 ? 1u : 0u;
            uint result = second - first - (1u - carryIn);
            if (flags && instruction.Rd != PC)
            {
                ulong sum = (ulong)(second) + (~first) + carryIn;
                *cpu.CPSR = (*cpu.CPSR & ~(N | Z | C | V)) | (result & N)
                                | (result == 0 ? Z : 0) | (sum > uint.MaxValue ? C : 0)
                                | (((~((second) ^ (~first)) & ((second) ^ result)) >> 3) & V);
            }
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && cpu.SPSR != null)
                    cpu.SetStatus(*cpu.SPSR);
                    cpu.runState->Address = (result) & ((*cpu.CPSR & T) != 0 ? ~1u : ~3u);
                    cpu.runState->Sequential = false;
                    cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, false);
                    cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, true);
                    int firmwareResult = cpu.DispatchFirmwareBranch(cpu.GPr[PC].u32 - (instruction.Mode == 0 ? 8u : 4u));
                    if (firmwareResult < 0)
                        return firmwareResult;
            }
            else
            {
                cpu.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_SBC(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint first = cpu.GPr[instruction.Rn].u32;
            bool carry = (*cpu.CPSR & C) != 0;
            bool flags = instruction.Mode != 0 || (instruction.Raw32 & 0x00100000) != 0;
            uint second;

            if (instruction.Mode == 0)
            {
                uint raw = instruction.Raw32;
                if ((raw & 0x02000000) != 0)
                {
                    int rotation = (int)((raw >> 8) & 15) * 2;
                    second = BitOperations.RotateRight(raw & 255, rotation);
                    if (rotation != 0)
                        carry = (second & N) != 0;
                }
                else
                {
                    bool registerShift = (raw & 16) != 0;
                    uint operand = cpu.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        cpu.runState->Count++;
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(cpu.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = cpu.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                first = cpu.GPr[instruction.Rd].u32;
                second = cpu.GPr[instruction.Rn].u32;
            }

            uint carryIn = (*cpu.CPSR & C) != 0 ? 1u : 0u;
            uint result = first - second - (1u - carryIn);
            if (flags && instruction.Rd != PC)
            {
                ulong sum = (ulong)(first) + (~second) + carryIn;
                *cpu.CPSR = (*cpu.CPSR & ~(N | Z | C | V)) | (result & N)
                                | (result == 0 ? Z : 0) | (sum > uint.MaxValue ? C : 0)
                                | (((~((first) ^ (~second)) & ((first) ^ result)) >> 3) & V);
            }
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && cpu.SPSR != null)
                    cpu.SetStatus(*cpu.SPSR);
                    cpu.runState->Address = (result) & ((*cpu.CPSR & T) != 0 ? ~1u : ~3u);
                    cpu.runState->Sequential = false;
                    cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, false);
                    cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, true);
                    int firmwareResult = cpu.DispatchFirmwareBranch(cpu.GPr[PC].u32 - (instruction.Mode == 0 ? 8u : 4u));
                    if (firmwareResult < 0)
                        return firmwareResult;
            }
            else
            {
                cpu.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_SMLAL(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint b = cpu.GPr[instruction.Rs].u32;
            ulong result = (ulong)((long)(int)cpu.GPr[instruction.Rm].u32 * (int)b);
            result += ((ulong)cpu.GPr[instruction.Rn].u32 << 32) | cpu.GPr[instruction.Rd].u32;

            int multiplyCycles = ((b & 0xffffff00) == 0 || (b & 0xffffff00) == 0xffffff00) ? 1
                            : ((b & 0xffff0000) == 0 || (b & 0xffff0000) == 0xffff0000) ? 2
                            : ((b & 0xff000000) == 0 || (b & 0xff000000) == 0xff000000) ? 3 : 4;
            cpu.runState->Count += multiplyCycles + 2;
            cpu.GPr[instruction.Rd].u32 = (uint)result;
            cpu.GPr[instruction.Rn].u32 = (uint)(result >> 32);
            if ((instruction.Raw32 & 0x100000) != 0)
                *cpu.CPSR = (*cpu.CPSR & ~(N | Z)) | ((uint)(result >> 32) & N) | (result == 0 ? Z : 0);

            return 0;
        }

        private static int _ASM_SMULL(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint b = cpu.GPr[instruction.Rs].u32;
            ulong result = (ulong)((long)(int)cpu.GPr[instruction.Rm].u32 * (int)b);

            int multiplyCycles = ((b & 0xffffff00) == 0 || (b & 0xffffff00) == 0xffffff00) ? 1
                            : ((b & 0xffff0000) == 0 || (b & 0xffff0000) == 0xffff0000) ? 2
                            : ((b & 0xff000000) == 0 || (b & 0xff000000) == 0xff000000) ? 3 : 4;
            cpu.runState->Count += multiplyCycles + 1;
            cpu.GPr[instruction.Rd].u32 = (uint)result;
            cpu.GPr[instruction.Rn].u32 = (uint)(result >> 32);
            if ((instruction.Raw32 & 0x100000) != 0)
                *cpu.CPSR = (*cpu.CPSR & ~(N | Z)) | ((uint)(result >> 32) & N) | (result == 0 ? Z : 0);

            return 0;
        }

        private static int _ASM_STM(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            int baseRegister = instruction.Rn;
            uint registers = instruction.RegList;
            int count = BitOperations.PopCount(registers);
            if (count == 0)
            {
                registers = 0x8000;
                count = 16;
            }

            bool ascending = instruction.Mode != 0 || (instruction.Raw32 & 0x00800000) != 0;
            bool before = instruction.Mode == 0 && (instruction.Raw32 & 0x01000000) != 0;
            bool writeback = instruction.Mode != 0 || (instruction.Raw32 & 0x00200000) != 0;
            bool userRegisters = instruction.Mode == 0 && (instruction.Raw32 & 0x00400000) != 0;
            uint original = cpu.GPr[baseRegister].u32;
            uint updated = ascending ? original + (uint)(count * 4) : original - (uint)(count * 4);
            uint address = ascending ? original + (before ? 4u : 0) : updated + (before ? 0 : 4u);
            bool first = true;
            int bank = (*cpu.CPSR & 31) switch
            {
                0x11 => 1, 0x12 => 2, 0x13 => 3, 0x17 => 4, 0x1B => 5, _ => 0
            };

            for (int register = 0; register < 16; register++)
            {
                if ((registers & (1u << register)) == 0)
                    continue;

                uint value = cpu.GPr[register].u32;
                if (userRegisters && (register == SP || register == LR) && bank != 0)
                    value = cpu.banked[register - SP];
                else if (userRegisters && register >= 8 && register <= 12 && bank == 1)
                    value = cpu.banked[18 + register - 8];
                if (register == PC)
                    value += instruction.Mode == 0 ? 4u : 2u;
                if (register == baseRegister && writeback && !first)
                    value = updated;
                cpu.GPr[DATA].u32 = value;
                cpu.bus.Write_CPU(cpu, address & ~3u, DATA, 32, !first);
                first = false;
                address += 4;
            }

            if (writeback)
                cpu.GPr[baseRegister].u32 = updated;
            cpu.runState->Sequential = false;
            return 0;
        }

        private static int _ASM_STR(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint raw = instruction.Raw32;
            uint address = cpu.GPr[instruction.Rn].u32;
            uint updated = address;
            bool writeback = false;

            if (instruction.Mode != 0)
            {
                if (instruction.Format == 29)
                    address &= ~3u;
                address += instruction.Format == 30 ? cpu.GPr[instruction.Rm].u32 : instruction.Immediate;
            }
            else
            {
                uint offset;
                if (instruction.Index is ARM7TDMI.OpIndexes.ASM_LDRH or ARM7TDMI.OpIndexes.ASM_LDRSH or ARM7TDMI.OpIndexes.ASM_LDRSB or ARM7TDMI.OpIndexes.ASM_STRH)
                {
                    offset = (raw & 0x400000) != 0
                                    ? ((raw >> 4) & 0xf0) | (raw & 15)
                                    : cpu.GPr[instruction.Rm].u32;
                }
                else if ((raw & 0x2000000) == 0)
                {
                    offset = instruction.Immediate;
                }
                else
                {
                    bool carry = (*cpu.CPSR & C) != 0;
                    offset = cpu.BarrelShift(cpu.GPr[instruction.Rm].u32, (int)((raw >> 5) & 3), instruction.Shift, false, ref carry);
                }

                updated = (raw & 0x800000) != 0 ? address + offset : address - offset;
                writeback = (raw & 0x1000000) == 0 || (raw & 0x200000) != 0;
                if ((raw & 0x1000000) != 0)
                    address = updated;
            }
            cpu.GPr[DATA].u32 = cpu.GPr[instruction.Rd].u32 + (instruction.Rd == PC ? 4u : 0);
            cpu.bus.Write_CPU(cpu, address, DATA, 32);
            if (writeback)
                cpu.GPr[instruction.Rn].u32 = updated;
            cpu.runState->Sequential = false;
            return 0;
        }

        private static int _ASM_STRB(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint raw = instruction.Raw32;
            uint address = cpu.GPr[instruction.Rn].u32;
            uint updated = address;
            bool writeback = false;

            if (instruction.Mode != 0)
            {
                if (instruction.Format == 29)
                    address &= ~3u;
                address += instruction.Format == 30 ? cpu.GPr[instruction.Rm].u32 : instruction.Immediate;
            }
            else
            {
                uint offset;
                if (instruction.Index is ARM7TDMI.OpIndexes.ASM_LDRH or ARM7TDMI.OpIndexes.ASM_LDRSH or ARM7TDMI.OpIndexes.ASM_LDRSB or ARM7TDMI.OpIndexes.ASM_STRH)
                {
                    offset = (raw & 0x400000) != 0
                                    ? ((raw >> 4) & 0xf0) | (raw & 15)
                                    : cpu.GPr[instruction.Rm].u32;
                }
                else if ((raw & 0x2000000) == 0)
                {
                    offset = instruction.Immediate;
                }
                else
                {
                    bool carry = (*cpu.CPSR & C) != 0;
                    offset = cpu.BarrelShift(cpu.GPr[instruction.Rm].u32, (int)((raw >> 5) & 3), instruction.Shift, false, ref carry);
                }

                updated = (raw & 0x800000) != 0 ? address + offset : address - offset;
                writeback = (raw & 0x1000000) == 0 || (raw & 0x200000) != 0;
                if ((raw & 0x1000000) != 0)
                    address = updated;
            }
            cpu.GPr[DATA].u32 = cpu.GPr[instruction.Rd].u32 + (instruction.Rd == PC ? 4u : 0);
            cpu.bus.Write_CPU(cpu, address, DATA, 8);
            if (writeback)
                cpu.GPr[instruction.Rn].u32 = updated;
            cpu.runState->Sequential = false;
            return 0;
        }

        private static int _ASM_STRH(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint raw = instruction.Raw32;
            uint address = cpu.GPr[instruction.Rn].u32;
            uint updated = address;
            bool writeback = false;

            if (instruction.Mode != 0)
            {
                if (instruction.Format == 29)
                    address &= ~3u;
                address += instruction.Format == 30 ? cpu.GPr[instruction.Rm].u32 : instruction.Immediate;
            }
            else
            {
                uint offset;
                if (instruction.Index is ARM7TDMI.OpIndexes.ASM_LDRH or ARM7TDMI.OpIndexes.ASM_LDRSH or ARM7TDMI.OpIndexes.ASM_LDRSB or ARM7TDMI.OpIndexes.ASM_STRH)
                {
                    offset = (raw & 0x400000) != 0
                                    ? ((raw >> 4) & 0xf0) | (raw & 15)
                                    : cpu.GPr[instruction.Rm].u32;
                }
                else if ((raw & 0x2000000) == 0)
                {
                    offset = instruction.Immediate;
                }
                else
                {
                    bool carry = (*cpu.CPSR & C) != 0;
                    offset = cpu.BarrelShift(cpu.GPr[instruction.Rm].u32, (int)((raw >> 5) & 3), instruction.Shift, false, ref carry);
                }

                updated = (raw & 0x800000) != 0 ? address + offset : address - offset;
                writeback = (raw & 0x1000000) == 0 || (raw & 0x200000) != 0;
                if ((raw & 0x1000000) != 0)
                    address = updated;
            }
            cpu.GPr[DATA].u32 = cpu.GPr[instruction.Rd].u32 + (instruction.Rd == PC ? 4u : 0);
            cpu.bus.Write_CPU(cpu, address, DATA, 16);
            if (writeback)
                cpu.GPr[instruction.Rn].u32 = updated;
            cpu.runState->Sequential = false;
            return 0;
        }

        private static int _ASM_SUB(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint first = cpu.GPr[instruction.Rn].u32;
            bool carry = (*cpu.CPSR & C) != 0;
            bool flags = instruction.Mode != 0 || (instruction.Raw32 & 0x00100000) != 0;
            uint second;

            if (instruction.Mode == 0)
            {
                uint raw = instruction.Raw32;
                if ((raw & 0x02000000) != 0)
                {
                    int rotation = (int)((raw >> 8) & 15) * 2;
                    second = BitOperations.RotateRight(raw & 255, rotation);
                    if (rotation != 0)
                        carry = (second & N) != 0;
                }
                else
                {
                    bool registerShift = (raw & 16) != 0;
                    uint operand = cpu.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        cpu.runState->Count++;
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(cpu.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = cpu.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                if (instruction.Format == 18)
                {
                    second = (instruction.Flags & 2) != 0 ? instruction.Immediate : cpu.GPr[instruction.Rm].u32;
                }
                else if (instruction.Format == 27)
                {
                    first = cpu.GPr[instruction.Rd].u32;
                    second = instruction.Immediate;
                }
                else if (instruction.Format == 32)
                {
                    first = cpu.GPr[SP].u32;
                    second = instruction.Immediate;
                    flags = false;
                }
                else
                {
                    first = cpu.GPr[instruction.Rd].u32;
                    second = cpu.GPr[instruction.Rn].u32;
                }
            }

            uint result = first - second;
            if (flags && instruction.Rd != PC)
            {
                ulong sum = (ulong)(first) + (~second) + 1u;
                *cpu.CPSR = (*cpu.CPSR & ~(N | Z | C | V)) | (result & N)
                                | (result == 0 ? Z : 0) | (sum > uint.MaxValue ? C : 0)
                                | (((~((first) ^ (~second)) & ((first) ^ result)) >> 3) & V);
            }
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && cpu.SPSR != null)
                    cpu.SetStatus(*cpu.SPSR);
                    cpu.runState->Address = (result) & ((*cpu.CPSR & T) != 0 ? ~1u : ~3u);
                    cpu.runState->Sequential = false;
                    cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, false);
                    cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, true);
                    int firmwareResult = cpu.DispatchFirmwareBranch(cpu.GPr[PC].u32 - (instruction.Mode == 0 ? 8u : 4u));
                    if (firmwareResult < 0)
                        return firmwareResult;
            }
            else
            {
                cpu.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_SWI(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            if (!cpu.UseBIOS)
            {
                uint nextAddress = cpu.runState->Address;
                int result = cpu.noBios.Execute(ref instruction);
                if (result >= 0 && cpu.runState->Address != nextAddress)
                    cpu.runState->GlobalIndex = RAMIndex(cpu.runState->Address);
                return result;
            }

            uint oldStatus = *cpu.CPSR;
            cpu.SetStatus((oldStatus & ~(31u | T)) | 0x13u | I);
            *cpu.SPSR = oldStatus;
            cpu.GPr[LR].u32 = cpu.runState->Address;
            cpu.runState->Address = 0x08;
            cpu.runState->Sequential = false;
            cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, false);
            cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, true);
            return 0;
        }

        private static int _ASM_SWP(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint address = cpu.GPr[instruction.Rn].u32;
            cpu.GPr[TMP].u32 = cpu.GPr[instruction.Rm].u32;
            cpu.bus.Read_CPU(cpu, address, DATA, 32);
            cpu.bus.Write_CPU(cpu, address, TMP, 32);
            cpu.GPr[instruction.Rd].u32 = cpu.GPr[DATA].u32;
            cpu.runState->Count++;
            cpu.runState->Sequential = false;
            return 0;
        }

        private static int _ASM_SWPB(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint address = cpu.GPr[instruction.Rn].u32;
            cpu.GPr[TMP].u32 = cpu.GPr[instruction.Rm].u32;
            cpu.bus.Read_CPU(cpu, address, DATA, 8);
            cpu.bus.Write_CPU(cpu, address, TMP, 8);
            cpu.GPr[instruction.Rd].u32 = cpu.GPr[DATA].u32;
            cpu.runState->Count++;
            cpu.runState->Sequential = false;
            return 0;
        }

        private static int _ASM_TEQ(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint first = cpu.GPr[instruction.Rn].u32;
            bool carry = (*cpu.CPSR & C) != 0;
            uint second;

            if (instruction.Mode == 0)
            {
                uint raw = instruction.Raw32;
                if ((raw & 0x02000000) != 0)
                {
                    int rotation = (int)((raw >> 8) & 15) * 2;
                    second = BitOperations.RotateRight(raw & 255, rotation);
                    if (rotation != 0)
                        carry = (second & N) != 0;
                }
                else
                {
                    bool registerShift = (raw & 16) != 0;
                    uint operand = cpu.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        cpu.runState->Count++;
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(cpu.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = cpu.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                first = cpu.GPr[instruction.Rd].u32;
                second = cpu.GPr[instruction.Rn].u32;
            }

            uint result = first ^ second;
            *cpu.CPSR = (*cpu.CPSR & ~(N | Z | C)) | (result & N)
                            | (result == 0 ? Z : 0) | (carry ? C : 0);
            return 0;
        }

        private static int _ASM_TST(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint first = cpu.GPr[instruction.Rn].u32;
            bool carry = (*cpu.CPSR & C) != 0;
            uint second;

            if (instruction.Mode == 0)
            {
                uint raw = instruction.Raw32;
                if ((raw & 0x02000000) != 0)
                {
                    int rotation = (int)((raw >> 8) & 15) * 2;
                    second = BitOperations.RotateRight(raw & 255, rotation);
                    if (rotation != 0)
                        carry = (second & N) != 0;
                }
                else
                {
                    bool registerShift = (raw & 16) != 0;
                    uint operand = cpu.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        cpu.runState->Count++;
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(cpu.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = cpu.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                first = cpu.GPr[instruction.Rd].u32;
                second = cpu.GPr[instruction.Rn].u32;
            }

            uint result = first & second;
            *cpu.CPSR = (*cpu.CPSR & ~(N | Z | C)) | (result & N)
                            | (result == 0 ? Z : 0) | (carry ? C : 0);
            return 0;
        }

        private static int _ASM_UMLAL(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint b = cpu.GPr[instruction.Rs].u32;
            ulong result = (ulong)cpu.GPr[instruction.Rm].u32 * b;
            result += ((ulong)cpu.GPr[instruction.Rn].u32 << 32) | cpu.GPr[instruction.Rd].u32;

            int multiplyCycles = (b & 0xffffff00) == 0 ? 1
                            : (b & 0xffff0000) == 0 ? 2
                            : (b & 0xff000000) == 0 ? 3 : 4;
            cpu.runState->Count += multiplyCycles + 2;
            cpu.GPr[instruction.Rd].u32 = (uint)result;
            cpu.GPr[instruction.Rn].u32 = (uint)(result >> 32);
            if ((instruction.Raw32 & 0x100000) != 0)
                *cpu.CPSR = (*cpu.CPSR & ~(N | Z)) | ((uint)(result >> 32) & N) | (result == 0 ? Z : 0);

            return 0;
        }

        private static int _ASM_UMULL(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint b = cpu.GPr[instruction.Rs].u32;
            ulong result = (ulong)cpu.GPr[instruction.Rm].u32 * b;

            int multiplyCycles = (b & 0xffffff00) == 0 ? 1
                            : (b & 0xffff0000) == 0 ? 2
                            : (b & 0xff000000) == 0 ? 3 : 4;
            cpu.runState->Count += multiplyCycles + 1;
            cpu.GPr[instruction.Rd].u32 = (uint)result;
            cpu.GPr[instruction.Rn].u32 = (uint)(result >> 32);
            if ((instruction.Raw32 & 0x100000) != 0)
                *cpu.CPSR = (*cpu.CPSR & ~(N | Z)) | ((uint)(result >> 32) & N) | (result == 0 ? Z : 0);

            return 0;
        }
    }
}
