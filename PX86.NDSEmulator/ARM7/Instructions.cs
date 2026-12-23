using System.Numerics;
using System.Runtime.CompilerServices;

namespace PX86.NDSEmulator.ARM7
{
    public unsafe partial class ARM7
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

        private static int _ASM_ADC(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint first = arm7.GPr[instruction.Rn].u32;
            bool carry = (*arm7.CPSR & C) != 0;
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
                    uint operand = arm7.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(arm7.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = arm7.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                first = arm7.GPr[instruction.Rd].u32;
                second = arm7.GPr[instruction.Rn].u32;
            }

            uint carryIn = (*arm7.CPSR & C) != 0 ? 1u : 0u;
            uint result = first + second + carryIn;
            if (flags && instruction.Rd != PC)
            {
                ulong sum = (ulong)(first) + (second) + carryIn;
                *arm7.CPSR = (*arm7.CPSR & ~(N | Z | C | V)) | (result & N)
                                | (result == 0 ? Z : 0) | (sum > uint.MaxValue ? C : 0)
                                | (((~((first) ^ (second)) & ((first) ^ result)) >> 3) & V);
            }
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && arm7.SPSR != null)
                    arm7.SetStatus(*arm7.SPSR);
                arm7.runState->Address = (result) & ((*arm7.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
            {
                arm7.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_ADD(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint first = arm7.GPr[instruction.Rn].u32;
            bool carry = (*arm7.CPSR & C) != 0;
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
                    uint operand = arm7.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(arm7.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = arm7.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                switch (instruction.Format)
                {
                    case 18: // ADD register / 3-bit immediate
                    second = (instruction.Flags & 2) != 0 ? instruction.Immediate : arm7.GPr[instruction.Rm].u32;
                    break;
                    case 27: // ADD 8-bit immediate
                    first = arm7.GPr[instruction.Rd].u32;
                    second = instruction.Immediate;
                    break;
                    case 25: // High-register ADD does not update CPSR
                    first = arm7.GPr[instruction.Rd].u32;
                    second = arm7.GPr[instruction.Rn].u32;
                    flags = false;
                    break;
                    case 16: // ADD PC-relative
                    first = arm7.GPr[PC].u32 & ~3u;
                    second = instruction.Immediate;
                    flags = false;
                    break;
                    case 17: // ADD SP-relative
                    first = arm7.GPr[SP].u32;
                    second = instruction.Immediate;
                    flags = false;
                    break;
                    case 32: // ADD SP, immediate
                    first = arm7.GPr[SP].u32;
                    second = instruction.Immediate;
                    flags = false;
                    break;
                    default:
                    first = arm7.GPr[instruction.Rn].u32;
                    second = arm7.GPr[instruction.Rm].u32;
                    break;
                }
            }

            uint result = first + second;
            if (flags && instruction.Rd != PC)
            {
                ulong sum = (ulong)(first) + (second) + 0u;
                *arm7.CPSR = (*arm7.CPSR & ~(N | Z | C | V)) | (result & N)
                                | (result == 0 ? Z : 0) | (sum > uint.MaxValue ? C : 0)
                                | (((~((first) ^ (second)) & ((first) ^ result)) >> 3) & V);
            }
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && arm7.SPSR != null)
                    arm7.SetStatus(*arm7.SPSR);
                arm7.runState->Address = (result) & ((*arm7.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
            {
                arm7.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_AND(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint first = arm7.GPr[instruction.Rn].u32;
            bool carry = (*arm7.CPSR & C) != 0;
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
                    uint operand = arm7.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(arm7.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = arm7.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                first = arm7.GPr[instruction.Rd].u32;
                second = arm7.GPr[instruction.Rn].u32;
            }

            uint result = first & second;
            if (flags && instruction.Rd != PC)
                *arm7.CPSR = (*arm7.CPSR & ~(N | Z | C)) | (result & N)
                            | (result == 0 ? Z : 0) | (carry ? C : 0);
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && arm7.SPSR != null)
                    arm7.SetStatus(*arm7.SPSR);
                arm7.runState->Address = (result) & ((*arm7.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
            {
                arm7.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_ASR(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            bool carry = (*arm7.CPSR & C) != 0;
            bool registerShift = instruction.Format == 19;
            uint value = arm7.GPr[registerShift ? instruction.Rd : instruction.Rn].u32;
            int amount = registerShift ? (int)(arm7.GPr[instruction.Rn].u32 & 255) : (int)instruction.Immediate;

            uint result = arm7.BarrelShift(value, 2, amount, registerShift, ref carry);

            *arm7.CPSR = (*arm7.CPSR & ~(N | Z | C)) | (result & N)
                            | (result == 0 ? Z : 0) | (carry ? C : 0);
            arm7.GPr[instruction.Rd].u32 = result;
            return 0;
        }

        private static int _ASM_B(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            if (instruction.Mode == 0)
            {
                arm7.runState->Address = (arm7.GPr[PC].u32 + (uint)((int)(instruction.AddressOffset << 8) >> 6)) & ((*arm7.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
            {
                bool execute = true;
                if (instruction.Format == 21)
                {
                    uint status = *arm7.CPSR;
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
                    arm7.runState->Address = (arm7.GPr[PC].u32 + instruction.Immediate) & ((*arm7.CPSR & T) != 0 ? ~1u : ~3u);
                }
            }
            return 0;
        }

        private static int _ASM_BIC(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint first = arm7.GPr[instruction.Rn].u32;
            bool carry = (*arm7.CPSR & C) != 0;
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
                    uint operand = arm7.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(arm7.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = arm7.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                first = arm7.GPr[instruction.Rd].u32;
                second = arm7.GPr[instruction.Rn].u32;
            }

            uint result = first & ~second;
            if (flags && instruction.Rd != PC)
                *arm7.CPSR = (*arm7.CPSR & ~(N | Z | C)) | (result & N)
                            | (result == 0 ? Z : 0) | (carry ? C : 0);
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && arm7.SPSR != null)
                    arm7.SetStatus(*arm7.SPSR);
                arm7.runState->Address = (result) & ((*arm7.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
            {
                arm7.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_BL(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            if (instruction.Mode == 0)
            {
                arm7.GPr[LR].u32 = arm7.runState->Address;
                arm7.runState->Address = (arm7.GPr[PC].u32 + (uint)((int)(instruction.AddressOffset << 8) >> 6)) & ((*arm7.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else if (instruction.Format == 22)
            {
                arm7.GPr[LR].u32 = arm7.GPr[PC].u32 + instruction.Immediate;
            }
            else
            {
                uint branchTarget = arm7.GPr[LR].u32 + instruction.Immediate;
                arm7.GPr[LR].u32 = arm7.runState->Address | 1;
                arm7.runState->Address = branchTarget & ((*arm7.CPSR & T) != 0 ? ~1u : ~3u);
            }
            return 0;
        }

        private static int _ASM_BX(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint target = arm7.GPr[instruction.Mode == 0 ? instruction.Rm : instruction.Rn].u32;
            *arm7.CPSR = (*arm7.CPSR & ~T) | ((target & 1) != 0 ? T : 0);
            arm7.runState->Address = (target) & ((*arm7.CPSR & T) != 0 ? ~1u : ~3u);

            return 0;
        }

        private static int _ASM_CMN(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint first = arm7.GPr[instruction.Rn].u32;
            bool carry = (*arm7.CPSR & C) != 0;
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
                    uint operand = arm7.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(arm7.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = arm7.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                first = arm7.GPr[instruction.Rd].u32;
                second = arm7.GPr[instruction.Rn].u32;
            }

            uint result = first + second;
            ulong sum = (ulong)(first) + (second) + 0u;
            *arm7.CPSR = (*arm7.CPSR & ~(N | Z | C | V)) | (result & N)
                            | (result == 0 ? Z : 0) | (sum > uint.MaxValue ? C : 0)
                            | (((~((first) ^ (second)) & ((first) ^ result)) >> 3) & V);
            return 0;
        }

        private static int _ASM_CMP(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint first = arm7.GPr[instruction.Rn].u32;
            bool carry = (*arm7.CPSR & C) != 0;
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
                    uint operand = arm7.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(arm7.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = arm7.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                first = arm7.GPr[instruction.Rd].u32;
                second = instruction.Format == 27 ? instruction.Immediate : arm7.GPr[instruction.Rn].u32;
            }

            uint result = first - second;
            ulong sum = (ulong)(first) + (~second) + 1u;
            *arm7.CPSR = (*arm7.CPSR & ~(N | Z | C | V)) | (result & N)
                            | (result == 0 ? Z : 0) | (sum > uint.MaxValue ? C : 0)
                            | (((~((first) ^ (~second)) & ((first) ^ result)) >> 3) & V);
            return 0;
        }

        private static int _ASM_EOR(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint first = arm7.GPr[instruction.Rn].u32;
            bool carry = (*arm7.CPSR & C) != 0;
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
                    uint operand = arm7.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(arm7.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = arm7.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                first = arm7.GPr[instruction.Rd].u32;
                second = arm7.GPr[instruction.Rn].u32;
            }

            uint result = first ^ second;
            if (flags && instruction.Rd != PC)
                *arm7.CPSR = (*arm7.CPSR & ~(N | Z | C)) | (result & N)
                            | (result == 0 ? Z : 0) | (carry ? C : 0);
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && arm7.SPSR != null)
                    arm7.SetStatus(*arm7.SPSR);
                arm7.runState->Address = (result) & ((*arm7.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
            {
                arm7.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_LDM(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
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
            uint original = arm7.GPr[baseRegister].u32;
            uint updated = ascending ? original + (uint)(count * 4) : original - (uint)(count * 4);
            uint address = ascending ? original + (before ? 4u : 0) : updated + (before ? 0 : 4u);
            uint loadedPC = 0, loadedBase = original;

            int bank = (*arm7.CPSR & 31) switch
            {
                0x11 => 1, 0x12 => 2, 0x13 => 3, 0x17 => 4, 0x1B => 5, _ => 0
            };

            for (int register = 0; register < 16; register++)
            {
                if ((registers & (1u << register)) == 0)
                    continue;

                if (arm7.tlb.TLB_Read(address & ~3u, 32, out arm7.GPr[DATA].u32) < 0) return -2;
                uint value = arm7.GPr[DATA].u32;
                if (register == PC)
                    loadedPC = value;
                else if (userRegisters && (register == SP || register == LR) && bank != 0)
                    arm7.banked[register - SP] = value;
                else if (userRegisters && register >= 8 && register <= 12 && bank == 1)
                    arm7.banked[18 + register - 8] = value;
                else if (register == baseRegister)
                    loadedBase = value;
                else
                    arm7.GPr[register].u32 = value;

                address += 4;
            }

            // A loaded base takes effect once every access is made (a stopped access re-runs it).
            if ((registers & (1u << baseRegister)) != 0)
                arm7.GPr[baseRegister].u32 = loadedBase;
            if (writeback && (registers & (1u << baseRegister)) == 0)
                arm7.GPr[baseRegister].u32 = updated;

            if ((registers & 0x8000) != 0)
            {
                if (instruction.Mode == 0 && (instruction.Raw32 & 0x00400000) != 0 && arm7.SPSR != null)
                    arm7.SetStatus(*arm7.SPSR);
                arm7.runState->Address = (loadedPC) & ((*arm7.CPSR & T) != 0 ? ~1u : ~3u);
            }

            return 0;
        }

        private static int _ASM_LDR(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint raw = instruction.Raw32;
            uint address = arm7.GPr[instruction.Rn].u32;
            uint updated = address;
            bool writeback = false;

            if (instruction.Mode != 0)
            {
                if (instruction.Format == 29)
                    address &= ~3u;
                address += instruction.Format == 30 ? arm7.GPr[instruction.Rm].u32 : instruction.Immediate;
            }
            else
            {
                uint offset;
                if (instruction.Index is ARM7TDMI.OpIndexes.ASM_LDRH or ARM7TDMI.OpIndexes.ASM_LDRSH or ARM7TDMI.OpIndexes.ASM_LDRSB or ARM7TDMI.OpIndexes.ASM_STRH)
                {
                    offset = (raw & 0x400000) != 0
                                    ? ((raw >> 4) & 0xf0) | (raw & 15)
                                    : arm7.GPr[instruction.Rm].u32;
                }
                else if ((raw & 0x2000000) == 0)
                {
                    offset = instruction.Immediate;
                }
                else
                {
                    bool carry = (*arm7.CPSR & C) != 0;
                    offset = arm7.BarrelShift(arm7.GPr[instruction.Rm].u32, (int)((raw >> 5) & 3), instruction.Shift, false, ref carry);
                }

                updated = (raw & 0x800000) != 0 ? address + offset : address - offset;
                writeback = (raw & 0x1000000) == 0 || (raw & 0x200000) != 0;
                if ((raw & 0x1000000) != 0)
                    address = updated;
            }
            if (arm7.tlb.TLB_Read(address, 32, out arm7.GPr[DATA].u32) < 0) return -2;
            uint value = arm7.GPr[DATA].u32;

            if (writeback)
                arm7.GPr[instruction.Rn].u32 = updated;
            if (instruction.Rd == PC)
            {
                arm7.runState->Address = (value) & ((*arm7.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
                arm7.GPr[instruction.Rd].u32 = value;

            return 0;
        }

        private static int _ASM_LDRB(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint raw = instruction.Raw32;
            uint address = arm7.GPr[instruction.Rn].u32;
            uint updated = address;
            bool writeback = false;

            if (instruction.Mode != 0)
            {
                if (instruction.Format == 29)
                    address &= ~3u;
                address += instruction.Format == 30 ? arm7.GPr[instruction.Rm].u32 : instruction.Immediate;
            }
            else
            {
                uint offset;
                if (instruction.Index is ARM7TDMI.OpIndexes.ASM_LDRH or ARM7TDMI.OpIndexes.ASM_LDRSH or ARM7TDMI.OpIndexes.ASM_LDRSB or ARM7TDMI.OpIndexes.ASM_STRH)
                {
                    offset = (raw & 0x400000) != 0
                                    ? ((raw >> 4) & 0xf0) | (raw & 15)
                                    : arm7.GPr[instruction.Rm].u32;
                }
                else if ((raw & 0x2000000) == 0)
                {
                    offset = instruction.Immediate;
                }
                else
                {
                    bool carry = (*arm7.CPSR & C) != 0;
                    offset = arm7.BarrelShift(arm7.GPr[instruction.Rm].u32, (int)((raw >> 5) & 3), instruction.Shift, false, ref carry);
                }

                updated = (raw & 0x800000) != 0 ? address + offset : address - offset;
                writeback = (raw & 0x1000000) == 0 || (raw & 0x200000) != 0;
                if ((raw & 0x1000000) != 0)
                    address = updated;
            }
            if (arm7.tlb.TLB_Read(address, 8, out arm7.GPr[DATA].u32) < 0) return -2;
            uint value = arm7.GPr[DATA].u32;

            if (writeback)
                arm7.GPr[instruction.Rn].u32 = updated;
            if (instruction.Rd == PC)
            {
                arm7.runState->Address = (value) & ((*arm7.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
                arm7.GPr[instruction.Rd].u32 = value;

            return 0;
        }

        private static int _ASM_LDRH(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint raw = instruction.Raw32;
            uint address = arm7.GPr[instruction.Rn].u32;
            uint updated = address;
            bool writeback = false;

            if (instruction.Mode != 0)
            {
                if (instruction.Format == 29)
                    address &= ~3u;
                address += instruction.Format == 30 ? arm7.GPr[instruction.Rm].u32 : instruction.Immediate;
            }
            else
            {
                uint offset;
                if (instruction.Index is ARM7TDMI.OpIndexes.ASM_LDRH or ARM7TDMI.OpIndexes.ASM_LDRSH or ARM7TDMI.OpIndexes.ASM_LDRSB or ARM7TDMI.OpIndexes.ASM_STRH)
                {
                    offset = (raw & 0x400000) != 0
                                    ? ((raw >> 4) & 0xf0) | (raw & 15)
                                    : arm7.GPr[instruction.Rm].u32;
                }
                else if ((raw & 0x2000000) == 0)
                {
                    offset = instruction.Immediate;
                }
                else
                {
                    bool carry = (*arm7.CPSR & C) != 0;
                    offset = arm7.BarrelShift(arm7.GPr[instruction.Rm].u32, (int)((raw >> 5) & 3), instruction.Shift, false, ref carry);
                }

                updated = (raw & 0x800000) != 0 ? address + offset : address - offset;
                writeback = (raw & 0x1000000) == 0 || (raw & 0x200000) != 0;
                if ((raw & 0x1000000) != 0)
                    address = updated;
            }
            if (arm7.tlb.TLB_Read(address, 16, out arm7.GPr[DATA].u32) < 0) return -2;
            uint value = arm7.GPr[DATA].u32;

            if (writeback)
                arm7.GPr[instruction.Rn].u32 = updated;
            if (instruction.Rd == PC)
            {
                arm7.runState->Address = (value) & ((*arm7.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
                arm7.GPr[instruction.Rd].u32 = value;

            return 0;
        }

        private static int _ASM_LDRSB(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint raw = instruction.Raw32;
            uint address = arm7.GPr[instruction.Rn].u32;
            uint updated = address;
            bool writeback = false;

            if (instruction.Mode != 0)
            {
                if (instruction.Format == 29)
                    address &= ~3u;
                address += instruction.Format == 30 ? arm7.GPr[instruction.Rm].u32 : instruction.Immediate;
            }
            else
            {
                uint offset;
                if (instruction.Index is ARM7TDMI.OpIndexes.ASM_LDRH or ARM7TDMI.OpIndexes.ASM_LDRSH or ARM7TDMI.OpIndexes.ASM_LDRSB or ARM7TDMI.OpIndexes.ASM_STRH)
                {
                    offset = (raw & 0x400000) != 0
                                    ? ((raw >> 4) & 0xf0) | (raw & 15)
                                    : arm7.GPr[instruction.Rm].u32;
                }
                else if ((raw & 0x2000000) == 0)
                {
                    offset = instruction.Immediate;
                }
                else
                {
                    bool carry = (*arm7.CPSR & C) != 0;
                    offset = arm7.BarrelShift(arm7.GPr[instruction.Rm].u32, (int)((raw >> 5) & 3), instruction.Shift, false, ref carry);
                }

                updated = (raw & 0x800000) != 0 ? address + offset : address - offset;
                writeback = (raw & 0x1000000) == 0 || (raw & 0x200000) != 0;
                if ((raw & 0x1000000) != 0)
                    address = updated;
            }
            if (arm7.tlb.TLB_Read(address, 8, out arm7.GPr[DATA].u32) < 0) return -2;
            uint value = arm7.GPr[DATA].u32;
            value = (uint)(int)(sbyte)value;

            if (writeback)
                arm7.GPr[instruction.Rn].u32 = updated;
            if (instruction.Rd == PC)
            {
                arm7.runState->Address = (value) & ((*arm7.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
                arm7.GPr[instruction.Rd].u32 = value;

            return 0;
        }

        private static int _ASM_LDRSH(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint raw = instruction.Raw32;
            uint address = arm7.GPr[instruction.Rn].u32;
            uint updated = address;
            bool writeback = false;

            if (instruction.Mode != 0)
            {
                if (instruction.Format == 29)
                    address &= ~3u;
                address += instruction.Format == 30 ? arm7.GPr[instruction.Rm].u32 : instruction.Immediate;
            }
            else
            {
                uint offset;
                if (instruction.Index is ARM7TDMI.OpIndexes.ASM_LDRH or ARM7TDMI.OpIndexes.ASM_LDRSH or ARM7TDMI.OpIndexes.ASM_LDRSB or ARM7TDMI.OpIndexes.ASM_STRH)
                {
                    offset = (raw & 0x400000) != 0
                                    ? ((raw >> 4) & 0xf0) | (raw & 15)
                                    : arm7.GPr[instruction.Rm].u32;
                }
                else if ((raw & 0x2000000) == 0)
                {
                    offset = instruction.Immediate;
                }
                else
                {
                    bool carry = (*arm7.CPSR & C) != 0;
                    offset = arm7.BarrelShift(arm7.GPr[instruction.Rm].u32, (int)((raw >> 5) & 3), instruction.Shift, false, ref carry);
                }

                updated = (raw & 0x800000) != 0 ? address + offset : address - offset;
                writeback = (raw & 0x1000000) == 0 || (raw & 0x200000) != 0;
                if ((raw & 0x1000000) != 0)
                    address = updated;
            }
            // An unaligned signed halfword load reads and sign-extends the addressed byte.
            bool unaligned = (address & 1) != 0;
            if (arm7.tlb.TLB_Read(address, unaligned ? 8 : 16, out arm7.GPr[DATA].u32) < 0) return -2;
            uint value = unaligned
                            ? (uint)(int)(sbyte)arm7.GPr[DATA].u32
                            : (uint)(int)(short)arm7.GPr[DATA].u32;

            if (writeback)
                arm7.GPr[instruction.Rn].u32 = updated;
            if (instruction.Rd == PC)
            {
                arm7.runState->Address = (value) & ((*arm7.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
                arm7.GPr[instruction.Rd].u32 = value;

            return 0;
        }

        private static int _ASM_LSL(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            bool carry = (*arm7.CPSR & C) != 0;
            bool registerShift = instruction.Format == 19;
            uint value = arm7.GPr[registerShift ? instruction.Rd : instruction.Rn].u32;
            int amount = registerShift ? (int)(arm7.GPr[instruction.Rn].u32 & 255) : (int)instruction.Immediate;

            uint result = arm7.BarrelShift(value, 0, amount, registerShift, ref carry);

            *arm7.CPSR = (*arm7.CPSR & ~(N | Z | C)) | (result & N)
                            | (result == 0 ? Z : 0) | (carry ? C : 0);
            arm7.GPr[instruction.Rd].u32 = result;
            return 0;
        }

        private static int _ASM_LSR(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            bool carry = (*arm7.CPSR & C) != 0;
            bool registerShift = instruction.Format == 19;
            uint value = arm7.GPr[registerShift ? instruction.Rd : instruction.Rn].u32;
            int amount = registerShift ? (int)(arm7.GPr[instruction.Rn].u32 & 255) : (int)instruction.Immediate;

            uint result = arm7.BarrelShift(value, 1, amount, registerShift, ref carry);

            *arm7.CPSR = (*arm7.CPSR & ~(N | Z | C)) | (result & N)
                            | (result == 0 ? Z : 0) | (carry ? C : 0);
            arm7.GPr[instruction.Rd].u32 = result;
            return 0;
        }

        private static int _ASM_MLA(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint b = arm7.GPr[instruction.Rs].u32;
            uint result = arm7.GPr[instruction.Rm].u32 * b + arm7.GPr[instruction.Rd].u32;

            arm7.GPr[instruction.Rn].u32 = result;
            if ((instruction.Raw32 & 0x100000) != 0)
                *arm7.CPSR = (*arm7.CPSR & ~(N | Z)) | (result & N) | (result == 0 ? Z : 0);

            return 0;
        }

        private static int _ASM_MOV(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            bool carry = (*arm7.CPSR & C) != 0;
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
                    uint operand = arm7.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(arm7.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = arm7.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
            }
            else
            {
                second = instruction.Format == 27 ? instruction.Immediate : arm7.GPr[instruction.Rn].u32;
                flags = instruction.Format != 25;
            }

            uint result = second;
            if (flags && instruction.Rd != PC)
                *arm7.CPSR = (*arm7.CPSR & ~(N | Z | C)) | (result & N)
                            | (result == 0 ? Z : 0) | (carry ? C : 0);
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && arm7.SPSR != null)
                    arm7.SetStatus(*arm7.SPSR);
                arm7.runState->Address = (result) & ((*arm7.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
            {
                arm7.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_MRS(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            arm7.GPr[instruction.Rd].u32 = (instruction.Raw32 & 0x400000) != 0 && arm7.SPSR != null
                            ? *arm7.SPSR : *arm7.CPSR;
            return 0;
        }

        private static int _ASM_MSR(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint raw = instruction.Raw32;
            uint value = (raw & 0x2000000) != 0
                            ? BitOperations.RotateRight(raw & 255, (int)((raw >> 8) & 15) * 2)
                            : arm7.GPr[instruction.Rm].u32;
            uint mask = ((raw & 0x80000) != 0 ? 0xf0000000u : 0)
                            | ((raw & 0x10000) != 0 ? 0xdfu : 0);

            if ((raw & 0x400000) != 0)
            {
                if (arm7.SPSR != null)
                {
                    // SPSR restores the saved execution state, including the Thumb bit.
                    if ((raw & 0x10000) != 0) mask |= T;
                    *arm7.SPSR = (*arm7.SPSR & ~mask) | (value & mask);
                }
            }
            else
            {
                if ((*arm7.CPSR & 31) == 0x10)
                    mask &= 0xf0000000;

                arm7.SetStatus((*arm7.CPSR & ~mask) | (value & mask));
            }
            return 0;
        }

        private static int _ASM_MUL(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint a = arm7.GPr[instruction.Mode == 0 ? instruction.Rm : instruction.Rd].u32;
            uint b = arm7.GPr[instruction.Mode == 0 ? instruction.Rs : instruction.Rn].u32;
            uint result = a * b;

            arm7.GPr[instruction.Mode == 0 ? instruction.Rn : instruction.Rd].u32 = result;
            if (instruction.Mode != 0 || (instruction.Raw32 & 0x100000) != 0)
                *arm7.CPSR = (*arm7.CPSR & ~(N | Z)) | (result & N) | (result == 0 ? Z : 0);

            return 0;
        }

        private static int _ASM_MVN(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            bool carry = (*arm7.CPSR & C) != 0;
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
                    uint operand = arm7.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(arm7.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = arm7.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
            }
            else
            {
                second = arm7.GPr[instruction.Rn].u32;
            }

            uint result = ~second;
            if (flags && instruction.Rd != PC)
                *arm7.CPSR = (*arm7.CPSR & ~(N | Z | C)) | (result & N)
                            | (result == 0 ? Z : 0) | (carry ? C : 0);
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && arm7.SPSR != null)
                    arm7.SetStatus(*arm7.SPSR);
                arm7.runState->Address = (result) & ((*arm7.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
            {
                arm7.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_NEG(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            bool carry = (*arm7.CPSR & C) != 0;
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
                    uint operand = arm7.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(arm7.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = arm7.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
            }
            else
            {
                second = arm7.GPr[instruction.Rn].u32;
            }

            uint result = 0u - second;
            if (flags && instruction.Rd != PC)
            {
                ulong sum = (ulong)(0u) + (~second) + 1u;
                *arm7.CPSR = (*arm7.CPSR & ~(N | Z | C | V)) | (result & N)
                                | (result == 0 ? Z : 0) | (sum > uint.MaxValue ? C : 0)
                                | (((~((0u) ^ (~second)) & ((0u) ^ result)) >> 3) & V);
            }
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && arm7.SPSR != null)
                    arm7.SetStatus(*arm7.SPSR);
                arm7.runState->Address = (result) & ((*arm7.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
            {
                arm7.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_ORR(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint first = arm7.GPr[instruction.Rn].u32;
            bool carry = (*arm7.CPSR & C) != 0;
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
                    uint operand = arm7.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(arm7.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = arm7.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                first = arm7.GPr[instruction.Rd].u32;
                second = arm7.GPr[instruction.Rn].u32;
            }

            uint result = first | second;
            if (flags && instruction.Rd != PC)
                *arm7.CPSR = (*arm7.CPSR & ~(N | Z | C)) | (result & N)
                            | (result == 0 ? Z : 0) | (carry ? C : 0);
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && arm7.SPSR != null)
                    arm7.SetStatus(*arm7.SPSR);
                arm7.runState->Address = (result) & ((*arm7.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
            {
                arm7.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_POP(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint registers = instruction.RegList;
            uint address = arm7.GPr[SP].u32;
            int count = BitOperations.PopCount(registers);
            uint loadedPC = 0;

            for (int register = 0; register < 16; register++)
            {
                if ((registers & (1u << register)) == 0)
                    continue;

                if (arm7.tlb.TLB_Read(address & ~3u, 32, out arm7.GPr[DATA].u32) < 0) return -2;
                if (register == PC)
                    loadedPC = arm7.GPr[DATA].u32;
                else
                    arm7.GPr[register].u32 = arm7.GPr[DATA].u32;
                address += 4;
            }

            arm7.GPr[SP].u32 += (uint)(count * 4);

            if ((registers & 0x8000) != 0)
            {
                arm7.runState->Address = (loadedPC) & ((*arm7.CPSR & T) != 0 ? ~1u : ~3u);
            }

            return 0;
        }

        private static int _ASM_PUSH(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint registers = instruction.RegList;
            uint count = (uint)BitOperations.PopCount(registers);
            uint address = arm7.GPr[SP].u32 - count * 4;

            // SP moves once every store is made (a stopped store re-runs the instruction).
            for (int register = 0; register < 16; register++)
            {
                if ((registers & (1u << register)) == 0)
                    continue;

                arm7.GPr[DATA].u32 = arm7.GPr[register].u32;
                if (arm7.tlb.TLB_Write(address & ~3u, 32, arm7.GPr[DATA].u32) < 0) return -2;
                address += 4;
            }
            arm7.GPr[SP].u32 -= count * 4;

            return 0;
        }

        private static int _ASM_ROR(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            bool carry = (*arm7.CPSR & C) != 0;
            bool registerShift = instruction.Format == 19;
            uint value = arm7.GPr[registerShift ? instruction.Rd : instruction.Rn].u32;
            int amount = registerShift ? (int)(arm7.GPr[instruction.Rn].u32 & 255) : (int)instruction.Immediate;

            uint result = arm7.BarrelShift(value, 3, amount, registerShift, ref carry);

            *arm7.CPSR = (*arm7.CPSR & ~(N | Z | C)) | (result & N)
                            | (result == 0 ? Z : 0) | (carry ? C : 0);
            arm7.GPr[instruction.Rd].u32 = result;
            return 0;
        }

        private static int _ASM_RSB(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint first = arm7.GPr[instruction.Rn].u32;
            bool carry = (*arm7.CPSR & C) != 0;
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
                    uint operand = arm7.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(arm7.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = arm7.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                first = arm7.GPr[instruction.Rd].u32;
                second = arm7.GPr[instruction.Rn].u32;
            }

            uint result = second - first;
            if (flags && instruction.Rd != PC)
            {
                ulong sum = (ulong)(second) + (~first) + 1u;
                *arm7.CPSR = (*arm7.CPSR & ~(N | Z | C | V)) | (result & N)
                                | (result == 0 ? Z : 0) | (sum > uint.MaxValue ? C : 0)
                                | (((~((second) ^ (~first)) & ((second) ^ result)) >> 3) & V);
            }
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && arm7.SPSR != null)
                    arm7.SetStatus(*arm7.SPSR);
                arm7.runState->Address = (result) & ((*arm7.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
            {
                arm7.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_RSC(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint first = arm7.GPr[instruction.Rn].u32;
            bool carry = (*arm7.CPSR & C) != 0;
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
                    uint operand = arm7.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(arm7.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = arm7.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                first = arm7.GPr[instruction.Rd].u32;
                second = arm7.GPr[instruction.Rn].u32;
            }

            uint carryIn = (*arm7.CPSR & C) != 0 ? 1u : 0u;
            uint result = second - first - (1u - carryIn);
            if (flags && instruction.Rd != PC)
            {
                ulong sum = (ulong)(second) + (~first) + carryIn;
                *arm7.CPSR = (*arm7.CPSR & ~(N | Z | C | V)) | (result & N)
                                | (result == 0 ? Z : 0) | (sum > uint.MaxValue ? C : 0)
                                | (((~((second) ^ (~first)) & ((second) ^ result)) >> 3) & V);
            }
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && arm7.SPSR != null)
                    arm7.SetStatus(*arm7.SPSR);
                arm7.runState->Address = (result) & ((*arm7.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
            {
                arm7.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_SBC(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint first = arm7.GPr[instruction.Rn].u32;
            bool carry = (*arm7.CPSR & C) != 0;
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
                    uint operand = arm7.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(arm7.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = arm7.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                first = arm7.GPr[instruction.Rd].u32;
                second = arm7.GPr[instruction.Rn].u32;
            }

            uint carryIn = (*arm7.CPSR & C) != 0 ? 1u : 0u;
            uint result = first - second - (1u - carryIn);
            if (flags && instruction.Rd != PC)
            {
                ulong sum = (ulong)(first) + (~second) + carryIn;
                *arm7.CPSR = (*arm7.CPSR & ~(N | Z | C | V)) | (result & N)
                                | (result == 0 ? Z : 0) | (sum > uint.MaxValue ? C : 0)
                                | (((~((first) ^ (~second)) & ((first) ^ result)) >> 3) & V);
            }
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && arm7.SPSR != null)
                    arm7.SetStatus(*arm7.SPSR);
                arm7.runState->Address = (result) & ((*arm7.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
            {
                arm7.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_SMLAL(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint b = arm7.GPr[instruction.Rs].u32;
            ulong result = (ulong)((long)(int)arm7.GPr[instruction.Rm].u32 * (int)b);
            result += ((ulong)arm7.GPr[instruction.Rn].u32 << 32) | arm7.GPr[instruction.Rd].u32;

            arm7.GPr[instruction.Rd].u32 = (uint)result;
            arm7.GPr[instruction.Rn].u32 = (uint)(result >> 32);
            if ((instruction.Raw32 & 0x100000) != 0)
                *arm7.CPSR = (*arm7.CPSR & ~(N | Z)) | ((uint)(result >> 32) & N) | (result == 0 ? Z : 0);

            return 0;
        }

        private static int _ASM_SMULL(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint b = arm7.GPr[instruction.Rs].u32;
            ulong result = (ulong)((long)(int)arm7.GPr[instruction.Rm].u32 * (int)b);

            arm7.GPr[instruction.Rd].u32 = (uint)result;
            arm7.GPr[instruction.Rn].u32 = (uint)(result >> 32);
            if ((instruction.Raw32 & 0x100000) != 0)
                *arm7.CPSR = (*arm7.CPSR & ~(N | Z)) | ((uint)(result >> 32) & N) | (result == 0 ? Z : 0);

            return 0;
        }

        private static int _ASM_STM(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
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
            uint original = arm7.GPr[baseRegister].u32;
            uint updated = ascending ? original + (uint)(count * 4) : original - (uint)(count * 4);
            uint address = ascending ? original + (before ? 4u : 0) : updated + (before ? 0 : 4u);

            int bank = (*arm7.CPSR & 31) switch
            {
                0x11 => 1, 0x12 => 2, 0x13 => 3, 0x17 => 4, 0x1B => 5, _ => 0
            };

            bool first = true;
            for (int register = 0; register < 16; register++)
            {
                if ((registers & (1u << register)) == 0)
                    continue;

                uint value = arm7.GPr[register].u32;
                if (userRegisters && (register == SP || register == LR) && bank != 0)
                    value = arm7.banked[register - SP];
                else if (userRegisters && register >= 8 && register <= 12 && bank == 1)
                    value = arm7.banked[18 + register - 8];
                if (register == PC)
                    value += instruction.Mode == 0 ? 4u : 2u;
                if (register == baseRegister && writeback && !first)
                    value = updated;
                arm7.GPr[DATA].u32 = value;
                if (arm7.tlb.TLB_Write(address & ~3u, 32, arm7.GPr[DATA].u32) < 0) return -2;

                first = false;
                address += 4;
            }

            if (writeback)
                arm7.GPr[baseRegister].u32 = updated;

            return 0;
        }

        private static int _ASM_STR(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint raw = instruction.Raw32;
            uint address = arm7.GPr[instruction.Rn].u32;
            uint updated = address;
            bool writeback = false;

            if (instruction.Mode != 0)
            {
                if (instruction.Format == 29)
                    address &= ~3u;
                address += instruction.Format == 30 ? arm7.GPr[instruction.Rm].u32 : instruction.Immediate;
            }
            else
            {
                uint offset;
                if (instruction.Index is ARM7TDMI.OpIndexes.ASM_LDRH or ARM7TDMI.OpIndexes.ASM_LDRSH or ARM7TDMI.OpIndexes.ASM_LDRSB or ARM7TDMI.OpIndexes.ASM_STRH)
                {
                    offset = (raw & 0x400000) != 0
                                    ? ((raw >> 4) & 0xf0) | (raw & 15)
                                    : arm7.GPr[instruction.Rm].u32;
                }
                else if ((raw & 0x2000000) == 0)
                {
                    offset = instruction.Immediate;
                }
                else
                {
                    bool carry = (*arm7.CPSR & C) != 0;
                    offset = arm7.BarrelShift(arm7.GPr[instruction.Rm].u32, (int)((raw >> 5) & 3), instruction.Shift, false, ref carry);
                }

                updated = (raw & 0x800000) != 0 ? address + offset : address - offset;
                writeback = (raw & 0x1000000) == 0 || (raw & 0x200000) != 0;
                if ((raw & 0x1000000) != 0)
                    address = updated;
            }
            arm7.GPr[DATA].u32 = arm7.GPr[instruction.Rd].u32 + (instruction.Rd == PC ? 4u : 0);
            if (arm7.tlb.TLB_Write(address, 32, arm7.GPr[DATA].u32) < 0) return -2;
            if (writeback)
                arm7.GPr[instruction.Rn].u32 = updated;

            return 0;
        }

        private static int _ASM_STRB(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint raw = instruction.Raw32;
            uint address = arm7.GPr[instruction.Rn].u32;
            uint updated = address;
            bool writeback = false;

            if (instruction.Mode != 0)
            {
                if (instruction.Format == 29)
                    address &= ~3u;
                address += instruction.Format == 30 ? arm7.GPr[instruction.Rm].u32 : instruction.Immediate;
            }
            else
            {
                uint offset;
                if (instruction.Index is ARM7TDMI.OpIndexes.ASM_LDRH or ARM7TDMI.OpIndexes.ASM_LDRSH or ARM7TDMI.OpIndexes.ASM_LDRSB or ARM7TDMI.OpIndexes.ASM_STRH)
                {
                    offset = (raw & 0x400000) != 0
                                    ? ((raw >> 4) & 0xf0) | (raw & 15)
                                    : arm7.GPr[instruction.Rm].u32;
                }
                else if ((raw & 0x2000000) == 0)
                {
                    offset = instruction.Immediate;
                }
                else
                {
                    bool carry = (*arm7.CPSR & C) != 0;
                    offset = arm7.BarrelShift(arm7.GPr[instruction.Rm].u32, (int)((raw >> 5) & 3), instruction.Shift, false, ref carry);
                }

                updated = (raw & 0x800000) != 0 ? address + offset : address - offset;
                writeback = (raw & 0x1000000) == 0 || (raw & 0x200000) != 0;
                if ((raw & 0x1000000) != 0)
                    address = updated;
            }
            arm7.GPr[DATA].u32 = arm7.GPr[instruction.Rd].u32 + (instruction.Rd == PC ? 4u : 0);
            if (arm7.tlb.TLB_Write(address, 8, arm7.GPr[DATA].u32) < 0) return -2;
            if (writeback)
                arm7.GPr[instruction.Rn].u32 = updated;

            return 0;
        }

        private static int _ASM_STRH(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint raw = instruction.Raw32;
            uint address = arm7.GPr[instruction.Rn].u32;
            uint updated = address;
            bool writeback = false;

            if (instruction.Mode != 0)
            {
                if (instruction.Format == 29)
                    address &= ~3u;
                address += instruction.Format == 30 ? arm7.GPr[instruction.Rm].u32 : instruction.Immediate;
            }
            else
            {
                uint offset;
                if (instruction.Index is ARM7TDMI.OpIndexes.ASM_LDRH or ARM7TDMI.OpIndexes.ASM_LDRSH or ARM7TDMI.OpIndexes.ASM_LDRSB or ARM7TDMI.OpIndexes.ASM_STRH)
                {
                    offset = (raw & 0x400000) != 0
                                    ? ((raw >> 4) & 0xf0) | (raw & 15)
                                    : arm7.GPr[instruction.Rm].u32;
                }
                else if ((raw & 0x2000000) == 0)
                {
                    offset = instruction.Immediate;
                }
                else
                {
                    bool carry = (*arm7.CPSR & C) != 0;
                    offset = arm7.BarrelShift(arm7.GPr[instruction.Rm].u32, (int)((raw >> 5) & 3), instruction.Shift, false, ref carry);
                }

                updated = (raw & 0x800000) != 0 ? address + offset : address - offset;
                writeback = (raw & 0x1000000) == 0 || (raw & 0x200000) != 0;
                if ((raw & 0x1000000) != 0)
                    address = updated;
            }
            arm7.GPr[DATA].u32 = arm7.GPr[instruction.Rd].u32 + (instruction.Rd == PC ? 4u : 0);
            if (arm7.tlb.TLB_Write(address, 16, arm7.GPr[DATA].u32) < 0) return -2;
            if (writeback)
                arm7.GPr[instruction.Rn].u32 = updated;

            return 0;
        }

        private static int _ASM_SUB(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint first = arm7.GPr[instruction.Rn].u32;
            bool carry = (*arm7.CPSR & C) != 0;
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
                    uint operand = arm7.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(arm7.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = arm7.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                if (instruction.Format == 18)
                {
                    second = (instruction.Flags & 2) != 0 ? instruction.Immediate : arm7.GPr[instruction.Rm].u32;
                }
                else if (instruction.Format == 27)
                {
                    first = arm7.GPr[instruction.Rd].u32;
                    second = instruction.Immediate;
                }
                else if (instruction.Format == 32)
                {
                    first = arm7.GPr[SP].u32;
                    second = instruction.Immediate;
                    flags = false;
                }
                else
                {
                    first = arm7.GPr[instruction.Rd].u32;
                    second = arm7.GPr[instruction.Rn].u32;
                }
            }

            uint result = first - second;
            if (flags && instruction.Rd != PC)
            {
                ulong sum = (ulong)(first) + (~second) + 1u;
                *arm7.CPSR = (*arm7.CPSR & ~(N | Z | C | V)) | (result & N)
                                | (result == 0 ? Z : 0) | (sum > uint.MaxValue ? C : 0)
                                | (((~((first) ^ (~second)) & ((first) ^ result)) >> 3) & V);
            }
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && arm7.SPSR != null)
                    arm7.SetStatus(*arm7.SPSR);
                arm7.runState->Address = (result) & ((*arm7.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
            {
                arm7.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_SWI(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint oldStatus = *arm7.CPSR;
            arm7.SetStatus((oldStatus & ~(31u | T)) | 0x13u | I);
            *arm7.SPSR = oldStatus;
            arm7.GPr[LR].u32 = arm7.runState->Address;
            arm7.runState->Address = 0x08u;

            return 0;
        }

        private static int _ASM_SWP(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint address = arm7.GPr[instruction.Rn].u32;
            arm7.GPr[TMP].u32 = arm7.GPr[instruction.Rm].u32;
            if (arm7.tlb.TLB_Read(address, 32, out arm7.GPr[DATA].u32) < 0) return -2;
            if (arm7.tlb.TLB_Write(address, 32, arm7.GPr[TMP].u32) < 0) return -2;
            arm7.GPr[instruction.Rd].u32 = arm7.GPr[DATA].u32;

            return 0;
        }

        private static int _ASM_SWPB(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint address = arm7.GPr[instruction.Rn].u32;
            arm7.GPr[TMP].u32 = arm7.GPr[instruction.Rm].u32;
            if (arm7.tlb.TLB_Read(address, 8, out arm7.GPr[DATA].u32) < 0) return -2;
            if (arm7.tlb.TLB_Write(address, 8, arm7.GPr[TMP].u32) < 0) return -2;
            arm7.GPr[instruction.Rd].u32 = arm7.GPr[DATA].u32;

            return 0;
        }

        private static int _ASM_TEQ(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint first = arm7.GPr[instruction.Rn].u32;
            bool carry = (*arm7.CPSR & C) != 0;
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
                    uint operand = arm7.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(arm7.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = arm7.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                first = arm7.GPr[instruction.Rd].u32;
                second = arm7.GPr[instruction.Rn].u32;
            }

            uint result = first ^ second;
            *arm7.CPSR = (*arm7.CPSR & ~(N | Z | C)) | (result & N)
                            | (result == 0 ? Z : 0) | (carry ? C : 0);
            return 0;
        }

        private static int _ASM_TST(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint first = arm7.GPr[instruction.Rn].u32;
            bool carry = (*arm7.CPSR & C) != 0;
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
                    uint operand = arm7.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(arm7.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = arm7.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                first = arm7.GPr[instruction.Rd].u32;
                second = arm7.GPr[instruction.Rn].u32;
            }

            uint result = first & second;
            *arm7.CPSR = (*arm7.CPSR & ~(N | Z | C)) | (result & N)
                            | (result == 0 ? Z : 0) | (carry ? C : 0);
            return 0;
        }

        private static int _ASM_UMLAL(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint b = arm7.GPr[instruction.Rs].u32;
            ulong result = (ulong)arm7.GPr[instruction.Rm].u32 * b;
            result += ((ulong)arm7.GPr[instruction.Rn].u32 << 32) | arm7.GPr[instruction.Rd].u32;

            arm7.GPr[instruction.Rd].u32 = (uint)result;
            arm7.GPr[instruction.Rn].u32 = (uint)(result >> 32);
            if ((instruction.Raw32 & 0x100000) != 0)
                *arm7.CPSR = (*arm7.CPSR & ~(N | Z)) | ((uint)(result >> 32) & N) | (result == 0 ? Z : 0);

            return 0;
        }

        private static int _ASM_UMULL(ARM7 arm7, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint b = arm7.GPr[instruction.Rs].u32;
            ulong result = (ulong)arm7.GPr[instruction.Rm].u32 * b;

            arm7.GPr[instruction.Rd].u32 = (uint)result;
            arm7.GPr[instruction.Rn].u32 = (uint)(result >> 32);
            if ((instruction.Raw32 & 0x100000) != 0)
                *arm7.CPSR = (*arm7.CPSR & ~(N | Z)) | ((uint)(result >> 32) & N) | (result == 0 ? Z : 0);

            return 0;
        }
    }
}
