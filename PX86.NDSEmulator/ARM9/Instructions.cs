using System.Numerics;
using System.Runtime.CompilerServices;

namespace PX86.NDSEmulator.ARM9
{
    public unsafe partial class ARM9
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

        private static int _ASM_ADC(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint first = arm9.GPr[instruction.Rn].u32;
            bool carry = (*arm9.CPSR & C) != 0;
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
                    uint operand = arm9.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(arm9.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = arm9.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                first = arm9.GPr[instruction.Rd].u32;
                second = arm9.GPr[instruction.Rn].u32;
            }

            uint carryIn = (*arm9.CPSR & C) != 0 ? 1u : 0u;
            uint result = first + second + carryIn;
            if (flags && instruction.Rd != PC)
            {
                ulong sum = (ulong)(first) + (second) + carryIn;
                *arm9.CPSR = (*arm9.CPSR & ~(N | Z | C | V)) | (result & N)
                                | (result == 0 ? Z : 0) | (sum > uint.MaxValue ? C : 0)
                                | (((~((first) ^ (second)) & ((first) ^ result)) >> 3) & V);
            }
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && arm9.SPSR != null)
                    arm9.SetStatus(*arm9.SPSR);
                arm9.runState->Address = (result) & ((*arm9.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
            {
                arm9.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_ADD(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint first = arm9.GPr[instruction.Rn].u32;
            bool carry = (*arm9.CPSR & C) != 0;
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
                    uint operand = arm9.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(arm9.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = arm9.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                switch (instruction.Format)
                {
                    case 27: // ADD register / 3-bit immediate
                    second = (instruction.Flags & 2) != 0 ? instruction.Immediate : arm9.GPr[instruction.Rm].u32;
                    break;
                    case 39: // ADD 8-bit immediate
                    first = arm9.GPr[instruction.Rd].u32;
                    second = instruction.Immediate;
                    break;
                    case 37: // High-register ADD does not update CPSR
                    first = arm9.GPr[instruction.Rd].u32;
                    second = arm9.GPr[instruction.Rn].u32;
                    flags = false;
                    break;
                    case 25: // ADD PC-relative
                    first = arm9.GPr[PC].u32 & ~3u;
                    second = instruction.Immediate;
                    flags = false;
                    break;
                    case 26: // ADD SP-relative
                    first = arm9.GPr[SP].u32;
                    second = instruction.Immediate;
                    flags = false;
                    break;
                    case 44: // ADD SP, immediate
                    first = arm9.GPr[SP].u32;
                    second = instruction.Immediate;
                    flags = false;
                    break;
                    default:
                    first = arm9.GPr[instruction.Rn].u32;
                    second = arm9.GPr[instruction.Rm].u32;
                    break;
                }
            }

            uint result = first + second;
            if (flags && instruction.Rd != PC)
            {
                ulong sum = (ulong)(first) + (second) + 0u;
                *arm9.CPSR = (*arm9.CPSR & ~(N | Z | C | V)) | (result & N)
                                | (result == 0 ? Z : 0) | (sum > uint.MaxValue ? C : 0)
                                | (((~((first) ^ (second)) & ((first) ^ result)) >> 3) & V);
            }
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && arm9.SPSR != null)
                    arm9.SetStatus(*arm9.SPSR);
                arm9.runState->Address = (result) & ((*arm9.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
            {
                arm9.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_AND(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint first = arm9.GPr[instruction.Rn].u32;
            bool carry = (*arm9.CPSR & C) != 0;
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
                    uint operand = arm9.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(arm9.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = arm9.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                first = arm9.GPr[instruction.Rd].u32;
                second = arm9.GPr[instruction.Rn].u32;
            }

            uint result = first & second;
            if (flags && instruction.Rd != PC)
                *arm9.CPSR = (*arm9.CPSR & ~(N | Z | C)) | (result & N)
                            | (result == 0 ? Z : 0) | (carry ? C : 0);
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && arm9.SPSR != null)
                    arm9.SetStatus(*arm9.SPSR);
                arm9.runState->Address = (result) & ((*arm9.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
            {
                arm9.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_ASR(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            bool carry = (*arm9.CPSR & C) != 0;
            bool registerShift = instruction.Format == 28;
            uint value = arm9.GPr[registerShift ? instruction.Rd : instruction.Rn].u32;
            int amount = registerShift ? (int)(arm9.GPr[instruction.Rn].u32 & 255) : (int)instruction.Immediate;

            uint result = arm9.BarrelShift(value, 2, amount, registerShift, ref carry);

            *arm9.CPSR = (*arm9.CPSR & ~(N | Z | C)) | (result & N)
                            | (result == 0 ? Z : 0) | (carry ? C : 0);
            arm9.GPr[instruction.Rd].u32 = result;
            return 0;
        }

        private static int _ASM_B(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            if (instruction.Mode == 0)
            {
                arm9.runState->Address = (arm9.GPr[PC].u32 + (uint)((int)(instruction.AddressOffset << 8) >> 6)) & ((*arm9.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
            {
                bool execute = true;
                if (instruction.Format == 30)
                {
                    uint status = *arm9.CPSR;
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
                    arm9.runState->Address = (arm9.GPr[PC].u32 + instruction.Immediate) & ((*arm9.CPSR & T) != 0 ? ~1u : ~3u);
                }
            }
            return 0;
        }

        private static int _ASM_BIC(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint first = arm9.GPr[instruction.Rn].u32;
            bool carry = (*arm9.CPSR & C) != 0;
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
                    uint operand = arm9.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(arm9.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = arm9.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                first = arm9.GPr[instruction.Rd].u32;
                second = arm9.GPr[instruction.Rn].u32;
            }

            uint result = first & ~second;
            if (flags && instruction.Rd != PC)
                *arm9.CPSR = (*arm9.CPSR & ~(N | Z | C)) | (result & N)
                            | (result == 0 ? Z : 0) | (carry ? C : 0);
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && arm9.SPSR != null)
                    arm9.SetStatus(*arm9.SPSR);
                arm9.runState->Address = (result) & ((*arm9.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
            {
                arm9.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_BL(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            if (instruction.Mode == 0)
            {
                arm9.GPr[LR].u32 = arm9.runState->Address;
                arm9.runState->Address = (arm9.GPr[PC].u32 + (uint)((int)(instruction.AddressOffset << 8) >> 6)) & ((*arm9.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else if (instruction.Format == 32)
            {
                arm9.GPr[LR].u32 = arm9.GPr[PC].u32 + instruction.Immediate;
            }
            else
            {
                uint branchTarget = arm9.GPr[LR].u32 + instruction.Immediate;
                arm9.GPr[LR].u32 = arm9.runState->Address | 1;
                arm9.runState->Address = branchTarget & ((*arm9.CPSR & T) != 0 ? ~1u : ~3u);
            }
            return 0;
        }

        private static int _ASM_BX(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint target = arm9.GPr[instruction.Mode == 0 ? instruction.Rm : instruction.Rn].u32;
            *arm9.CPSR = (*arm9.CPSR & ~T) | ((target & 1) != 0 ? T : 0);
            arm9.runState->Address = (target) & ((*arm9.CPSR & T) != 0 ? ~1u : ~3u);

            return 0;
        }

        private static int _ASM_CMN(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint first = arm9.GPr[instruction.Rn].u32;
            bool carry = (*arm9.CPSR & C) != 0;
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
                    uint operand = arm9.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(arm9.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = arm9.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                first = arm9.GPr[instruction.Rd].u32;
                second = arm9.GPr[instruction.Rn].u32;
            }

            uint result = first + second;
            ulong sum = (ulong)(first) + (second) + 0u;
            *arm9.CPSR = (*arm9.CPSR & ~(N | Z | C | V)) | (result & N)
                            | (result == 0 ? Z : 0) | (sum > uint.MaxValue ? C : 0)
                            | (((~((first) ^ (second)) & ((first) ^ result)) >> 3) & V);
            return 0;
        }

        private static int _ASM_CMP(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint first = arm9.GPr[instruction.Rn].u32;
            bool carry = (*arm9.CPSR & C) != 0;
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
                    uint operand = arm9.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(arm9.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = arm9.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                first = arm9.GPr[instruction.Rd].u32;
                second = instruction.Format == 39 ? instruction.Immediate : arm9.GPr[instruction.Rn].u32;
            }

            uint result = first - second;
            ulong sum = (ulong)(first) + (~second) + 1u;
            *arm9.CPSR = (*arm9.CPSR & ~(N | Z | C | V)) | (result & N)
                            | (result == 0 ? Z : 0) | (sum > uint.MaxValue ? C : 0)
                            | (((~((first) ^ (~second)) & ((first) ^ result)) >> 3) & V);
            return 0;
        }

        private static int _ASM_EOR(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint first = arm9.GPr[instruction.Rn].u32;
            bool carry = (*arm9.CPSR & C) != 0;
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
                    uint operand = arm9.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(arm9.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = arm9.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                first = arm9.GPr[instruction.Rd].u32;
                second = arm9.GPr[instruction.Rn].u32;
            }

            uint result = first ^ second;
            if (flags && instruction.Rd != PC)
                *arm9.CPSR = (*arm9.CPSR & ~(N | Z | C)) | (result & N)
                            | (result == 0 ? Z : 0) | (carry ? C : 0);
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && arm9.SPSR != null)
                    arm9.SetStatus(*arm9.SPSR);
                arm9.runState->Address = (result) & ((*arm9.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
            {
                arm9.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_LDM(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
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
            uint original = arm9.GPr[baseRegister].u32;
            uint updated = ascending ? original + (uint)(count * 4) : original - (uint)(count * 4);
            uint address = ascending ? original + (before ? 4u : 0) : updated + (before ? 0 : 4u);
            uint loadedPC = 0, loadedBase = original;

            int bank = (*arm9.CPSR & 31) switch
            {
                0x11 => 1, 0x12 => 2, 0x13 => 3, 0x17 => 4, 0x1B => 5, _ => 0
            };

            for (int register = 0; register < 16; register++)
            {
                if ((registers & (1u << register)) == 0)
                    continue;

                if (arm9.tlb.TLB_Read(address & ~3u, 32, out arm9.GPr[DATA].u32) < 0) return -2;
                uint value = arm9.GPr[DATA].u32;
                if (register == PC)
                    loadedPC = value;
                else if (userRegisters && (register == SP || register == LR) && bank != 0)
                    arm9.banked[register - SP] = value;
                else if (userRegisters && register >= 8 && register <= 12 && bank == 1)
                    arm9.banked[18 + register - 8] = value;
                else if (register == baseRegister)
                    loadedBase = value;
                else
                    arm9.GPr[register].u32 = value;

                address += 4;
            }

            // A loaded base takes effect once every access is made (a stopped access re-runs it).
            if ((registers & (1u << baseRegister)) != 0)
                arm9.GPr[baseRegister].u32 = loadedBase;
            if (writeback && (registers & (1u << baseRegister)) == 0)
                arm9.GPr[baseRegister].u32 = updated;

            if ((registers & 0x8000) != 0)
            {
                if (instruction.Mode == 0 && (instruction.Raw32 & 0x00400000) != 0 && arm9.SPSR != null)
                    arm9.SetStatus(*arm9.SPSR);
                else
                    *arm9.CPSR = (*arm9.CPSR & ~T) | ((loadedPC & 1) != 0 ? T : 0);
                arm9.runState->Address = (loadedPC) & ((*arm9.CPSR & T) != 0 ? ~1u : ~3u);
            }

            return 0;
        }

        private static int _ASM_LDR(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint raw = instruction.Raw32;
            uint address = arm9.GPr[instruction.Rn].u32;
            uint updated = address;
            bool writeback = false;

            if (instruction.Mode != 0)
            {
                if (instruction.Format == 41)
                    address &= ~3u;
                address += instruction.Format == 42 ? arm9.GPr[instruction.Rm].u32 : instruction.Immediate;
            }
            else
            {
                uint offset;
                if (instruction.Index is ARM946ES.OpIndexes.ASM_LDRH or ARM946ES.OpIndexes.ASM_LDRSH or ARM946ES.OpIndexes.ASM_LDRSB or ARM946ES.OpIndexes.ASM_STRH)
                {
                    offset = (raw & 0x400000) != 0
                                    ? ((raw >> 4) & 0xf0) | (raw & 15)
                                    : arm9.GPr[instruction.Rm].u32;
                }
                else if ((raw & 0x2000000) == 0)
                {
                    offset = instruction.Immediate;
                }
                else
                {
                    bool carry = (*arm9.CPSR & C) != 0;
                    offset = arm9.BarrelShift(arm9.GPr[instruction.Rm].u32, (int)((raw >> 5) & 3), instruction.Shift, false, ref carry);
                }

                updated = (raw & 0x800000) != 0 ? address + offset : address - offset;
                writeback = (raw & 0x1000000) == 0 || (raw & 0x200000) != 0;
                if ((raw & 0x1000000) != 0)
                    address = updated;
            }
            if (arm9.tlb.TLB_Read(address, 32, out arm9.GPr[DATA].u32) < 0) return -2;
            uint value = arm9.GPr[DATA].u32;

            if (writeback)
                arm9.GPr[instruction.Rn].u32 = updated;
            if (instruction.Rd == PC)
            {
                *arm9.CPSR = (*arm9.CPSR & ~T) | ((value & 1) != 0 ? T : 0);
                arm9.runState->Address = (value) & ((*arm9.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
                arm9.GPr[instruction.Rd].u32 = value;

            return 0;
        }

        private static int _ASM_LDRB(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint raw = instruction.Raw32;
            uint address = arm9.GPr[instruction.Rn].u32;
            uint updated = address;
            bool writeback = false;

            if (instruction.Mode != 0)
            {
                if (instruction.Format == 41)
                    address &= ~3u;
                address += instruction.Format == 42 ? arm9.GPr[instruction.Rm].u32 : instruction.Immediate;
            }
            else
            {
                uint offset;
                if (instruction.Index is ARM946ES.OpIndexes.ASM_LDRH or ARM946ES.OpIndexes.ASM_LDRSH or ARM946ES.OpIndexes.ASM_LDRSB or ARM946ES.OpIndexes.ASM_STRH)
                {
                    offset = (raw & 0x400000) != 0
                                    ? ((raw >> 4) & 0xf0) | (raw & 15)
                                    : arm9.GPr[instruction.Rm].u32;
                }
                else if ((raw & 0x2000000) == 0)
                {
                    offset = instruction.Immediate;
                }
                else
                {
                    bool carry = (*arm9.CPSR & C) != 0;
                    offset = arm9.BarrelShift(arm9.GPr[instruction.Rm].u32, (int)((raw >> 5) & 3), instruction.Shift, false, ref carry);
                }

                updated = (raw & 0x800000) != 0 ? address + offset : address - offset;
                writeback = (raw & 0x1000000) == 0 || (raw & 0x200000) != 0;
                if ((raw & 0x1000000) != 0)
                    address = updated;
            }
            if (arm9.tlb.TLB_Read(address, 8, out arm9.GPr[DATA].u32) < 0) return -2;
            uint value = arm9.GPr[DATA].u32;

            if (writeback)
                arm9.GPr[instruction.Rn].u32 = updated;
            if (instruction.Rd == PC)
            {
                arm9.runState->Address = (value) & ((*arm9.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
                arm9.GPr[instruction.Rd].u32 = value;

            return 0;
        }

        private static int _ASM_LDRH(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint raw = instruction.Raw32;
            uint address = arm9.GPr[instruction.Rn].u32;
            uint updated = address;
            bool writeback = false;

            if (instruction.Mode != 0)
            {
                if (instruction.Format == 41)
                    address &= ~3u;
                address += instruction.Format == 42 ? arm9.GPr[instruction.Rm].u32 : instruction.Immediate;
            }
            else
            {
                uint offset;
                if (instruction.Index is ARM946ES.OpIndexes.ASM_LDRH or ARM946ES.OpIndexes.ASM_LDRSH or ARM946ES.OpIndexes.ASM_LDRSB or ARM946ES.OpIndexes.ASM_STRH)
                {
                    offset = (raw & 0x400000) != 0
                                    ? ((raw >> 4) & 0xf0) | (raw & 15)
                                    : arm9.GPr[instruction.Rm].u32;
                }
                else if ((raw & 0x2000000) == 0)
                {
                    offset = instruction.Immediate;
                }
                else
                {
                    bool carry = (*arm9.CPSR & C) != 0;
                    offset = arm9.BarrelShift(arm9.GPr[instruction.Rm].u32, (int)((raw >> 5) & 3), instruction.Shift, false, ref carry);
                }

                updated = (raw & 0x800000) != 0 ? address + offset : address - offset;
                writeback = (raw & 0x1000000) == 0 || (raw & 0x200000) != 0;
                if ((raw & 0x1000000) != 0)
                    address = updated;
            }
            if (arm9.tlb.TLB_Read(address, 16, out arm9.GPr[DATA].u32) < 0) return -2;
            uint value = arm9.GPr[DATA].u32;

            if (writeback)
                arm9.GPr[instruction.Rn].u32 = updated;
            if (instruction.Rd == PC)
            {
                arm9.runState->Address = (value) & ((*arm9.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
                arm9.GPr[instruction.Rd].u32 = value;

            return 0;
        }

        private static int _ASM_LDRSB(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint raw = instruction.Raw32;
            uint address = arm9.GPr[instruction.Rn].u32;
            uint updated = address;
            bool writeback = false;

            if (instruction.Mode != 0)
            {
                if (instruction.Format == 41)
                    address &= ~3u;
                address += instruction.Format == 42 ? arm9.GPr[instruction.Rm].u32 : instruction.Immediate;
            }
            else
            {
                uint offset;
                if (instruction.Index is ARM946ES.OpIndexes.ASM_LDRH or ARM946ES.OpIndexes.ASM_LDRSH or ARM946ES.OpIndexes.ASM_LDRSB or ARM946ES.OpIndexes.ASM_STRH)
                {
                    offset = (raw & 0x400000) != 0
                                    ? ((raw >> 4) & 0xf0) | (raw & 15)
                                    : arm9.GPr[instruction.Rm].u32;
                }
                else if ((raw & 0x2000000) == 0)
                {
                    offset = instruction.Immediate;
                }
                else
                {
                    bool carry = (*arm9.CPSR & C) != 0;
                    offset = arm9.BarrelShift(arm9.GPr[instruction.Rm].u32, (int)((raw >> 5) & 3), instruction.Shift, false, ref carry);
                }

                updated = (raw & 0x800000) != 0 ? address + offset : address - offset;
                writeback = (raw & 0x1000000) == 0 || (raw & 0x200000) != 0;
                if ((raw & 0x1000000) != 0)
                    address = updated;
            }
            if (arm9.tlb.TLB_Read(address, 8, out arm9.GPr[DATA].u32) < 0) return -2;
            uint value = arm9.GPr[DATA].u32;
            value = (uint)(int)(sbyte)value;

            if (writeback)
                arm9.GPr[instruction.Rn].u32 = updated;
            if (instruction.Rd == PC)
            {
                arm9.runState->Address = (value) & ((*arm9.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
                arm9.GPr[instruction.Rd].u32 = value;

            return 0;
        }

        private static int _ASM_LDRSH(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint raw = instruction.Raw32;
            uint address = arm9.GPr[instruction.Rn].u32;
            uint updated = address;
            bool writeback = false;

            if (instruction.Mode != 0)
            {
                if (instruction.Format == 41)
                    address &= ~3u;
                address += instruction.Format == 42 ? arm9.GPr[instruction.Rm].u32 : instruction.Immediate;
            }
            else
            {
                uint offset;
                if (instruction.Index is ARM946ES.OpIndexes.ASM_LDRH or ARM946ES.OpIndexes.ASM_LDRSH or ARM946ES.OpIndexes.ASM_LDRSB or ARM946ES.OpIndexes.ASM_STRH)
                {
                    offset = (raw & 0x400000) != 0
                                    ? ((raw >> 4) & 0xf0) | (raw & 15)
                                    : arm9.GPr[instruction.Rm].u32;
                }
                else if ((raw & 0x2000000) == 0)
                {
                    offset = instruction.Immediate;
                }
                else
                {
                    bool carry = (*arm9.CPSR & C) != 0;
                    offset = arm9.BarrelShift(arm9.GPr[instruction.Rm].u32, (int)((raw >> 5) & 3), instruction.Shift, false, ref carry);
                }

                updated = (raw & 0x800000) != 0 ? address + offset : address - offset;
                writeback = (raw & 0x1000000) == 0 || (raw & 0x200000) != 0;
                if ((raw & 0x1000000) != 0)
                    address = updated;
            }
            // An unaligned signed halfword load reads and sign-extends the addressed byte.
            bool unaligned = (address & 1) != 0;
            if (arm9.tlb.TLB_Read(address, unaligned ? 8 : 16, out arm9.GPr[DATA].u32) < 0) return -2;
            uint value = unaligned
                            ? (uint)(int)(sbyte)arm9.GPr[DATA].u32
                            : (uint)(int)(short)arm9.GPr[DATA].u32;

            if (writeback)
                arm9.GPr[instruction.Rn].u32 = updated;
            if (instruction.Rd == PC)
            {
                arm9.runState->Address = (value) & ((*arm9.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
                arm9.GPr[instruction.Rd].u32 = value;

            return 0;
        }

        private static int _ASM_LSL(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            bool carry = (*arm9.CPSR & C) != 0;
            bool registerShift = instruction.Format == 28;
            uint value = arm9.GPr[registerShift ? instruction.Rd : instruction.Rn].u32;
            int amount = registerShift ? (int)(arm9.GPr[instruction.Rn].u32 & 255) : (int)instruction.Immediate;

            uint result = arm9.BarrelShift(value, 0, amount, registerShift, ref carry);

            *arm9.CPSR = (*arm9.CPSR & ~(N | Z | C)) | (result & N)
                            | (result == 0 ? Z : 0) | (carry ? C : 0);
            arm9.GPr[instruction.Rd].u32 = result;
            return 0;
        }

        private static int _ASM_LSR(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            bool carry = (*arm9.CPSR & C) != 0;
            bool registerShift = instruction.Format == 28;
            uint value = arm9.GPr[registerShift ? instruction.Rd : instruction.Rn].u32;
            int amount = registerShift ? (int)(arm9.GPr[instruction.Rn].u32 & 255) : (int)instruction.Immediate;

            uint result = arm9.BarrelShift(value, 1, amount, registerShift, ref carry);

            *arm9.CPSR = (*arm9.CPSR & ~(N | Z | C)) | (result & N)
                            | (result == 0 ? Z : 0) | (carry ? C : 0);
            arm9.GPr[instruction.Rd].u32 = result;
            return 0;
        }

        private static int _ASM_MLA(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint b = arm9.GPr[instruction.Rs].u32;
            uint result = arm9.GPr[instruction.Rm].u32 * b + arm9.GPr[instruction.Rd].u32;

            arm9.GPr[instruction.Rn].u32 = result;
            if ((instruction.Raw32 & 0x100000) != 0)
                *arm9.CPSR = (*arm9.CPSR & ~(N | Z)) | (result & N) | (result == 0 ? Z : 0);

            return 0;
        }

        private static int _ASM_MOV(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            bool carry = (*arm9.CPSR & C) != 0;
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
                    uint operand = arm9.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(arm9.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = arm9.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
            }
            else
            {
                second = instruction.Format == 39 ? instruction.Immediate : arm9.GPr[instruction.Rn].u32;
                flags = instruction.Format != 37;
            }

            uint result = second;
            if (flags && instruction.Rd != PC)
                *arm9.CPSR = (*arm9.CPSR & ~(N | Z | C)) | (result & N)
                            | (result == 0 ? Z : 0) | (carry ? C : 0);
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && arm9.SPSR != null)
                    arm9.SetStatus(*arm9.SPSR);
                arm9.runState->Address = (result) & ((*arm9.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
            {
                arm9.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_MRS(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            arm9.GPr[instruction.Rd].u32 = (instruction.Raw32 & 0x400000) != 0 && arm9.SPSR != null
                            ? *arm9.SPSR : *arm9.CPSR;
            return 0;
        }

        private static int _ASM_MSR(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint raw = instruction.Raw32;
            uint value = (raw & 0x2000000) != 0
                            ? BitOperations.RotateRight(raw & 255, (int)((raw >> 8) & 15) * 2)
                            : arm9.GPr[instruction.Rm].u32;
            uint mask = ((raw & 0x80000) != 0 ? 0xf8000000u : 0)
                            | ((raw & 0x10000) != 0 ? 0xdfu : 0);

            if ((raw & 0x400000) != 0)
            {
                if (arm9.SPSR != null)
                {
                    // SPSR restores the saved execution state, including the Thumb bit.
                    if ((raw & 0x10000) != 0) mask |= T;
                    *arm9.SPSR = (*arm9.SPSR & ~mask) | (value & mask);
                }
            }
            else
            {
                if ((*arm9.CPSR & 31) == 0x10)
                    mask &= 0xf8000000;

                arm9.SetStatus((*arm9.CPSR & ~mask) | (value & mask));
            }
            return 0;
        }

        private static int _ASM_MUL(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint a = arm9.GPr[instruction.Mode == 0 ? instruction.Rm : instruction.Rd].u32;
            uint b = arm9.GPr[instruction.Mode == 0 ? instruction.Rs : instruction.Rn].u32;
            uint result = a * b;

            arm9.GPr[instruction.Mode == 0 ? instruction.Rn : instruction.Rd].u32 = result;
            if (instruction.Mode != 0 || (instruction.Raw32 & 0x100000) != 0)
                *arm9.CPSR = (*arm9.CPSR & ~(N | Z)) | (result & N) | (result == 0 ? Z : 0);

            return 0;
        }

        private static int _ASM_MVN(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            bool carry = (*arm9.CPSR & C) != 0;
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
                    uint operand = arm9.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(arm9.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = arm9.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
            }
            else
            {
                second = arm9.GPr[instruction.Rn].u32;
            }

            uint result = ~second;
            if (flags && instruction.Rd != PC)
                *arm9.CPSR = (*arm9.CPSR & ~(N | Z | C)) | (result & N)
                            | (result == 0 ? Z : 0) | (carry ? C : 0);
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && arm9.SPSR != null)
                    arm9.SetStatus(*arm9.SPSR);
                arm9.runState->Address = (result) & ((*arm9.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
            {
                arm9.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_NEG(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            bool carry = (*arm9.CPSR & C) != 0;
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
                    uint operand = arm9.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(arm9.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = arm9.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
            }
            else
            {
                second = arm9.GPr[instruction.Rn].u32;
            }

            uint result = 0u - second;
            if (flags && instruction.Rd != PC)
            {
                ulong sum = (ulong)(0u) + (~second) + 1u;
                *arm9.CPSR = (*arm9.CPSR & ~(N | Z | C | V)) | (result & N)
                                | (result == 0 ? Z : 0) | (sum > uint.MaxValue ? C : 0)
                                | (((~((0u) ^ (~second)) & ((0u) ^ result)) >> 3) & V);
            }
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && arm9.SPSR != null)
                    arm9.SetStatus(*arm9.SPSR);
                arm9.runState->Address = (result) & ((*arm9.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
            {
                arm9.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_ORR(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint first = arm9.GPr[instruction.Rn].u32;
            bool carry = (*arm9.CPSR & C) != 0;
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
                    uint operand = arm9.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(arm9.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = arm9.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                first = arm9.GPr[instruction.Rd].u32;
                second = arm9.GPr[instruction.Rn].u32;
            }

            uint result = first | second;
            if (flags && instruction.Rd != PC)
                *arm9.CPSR = (*arm9.CPSR & ~(N | Z | C)) | (result & N)
                            | (result == 0 ? Z : 0) | (carry ? C : 0);
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && arm9.SPSR != null)
                    arm9.SetStatus(*arm9.SPSR);
                arm9.runState->Address = (result) & ((*arm9.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
            {
                arm9.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_POP(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint registers = instruction.RegList;
            uint address = arm9.GPr[SP].u32;
            int count = BitOperations.PopCount(registers);
            uint loadedPC = 0;

            for (int register = 0; register < 16; register++)
            {
                if ((registers & (1u << register)) == 0)
                    continue;

                if (arm9.tlb.TLB_Read(address & ~3u, 32, out arm9.GPr[DATA].u32) < 0) return -2;
                if (register == PC)
                    loadedPC = arm9.GPr[DATA].u32;
                else
                    arm9.GPr[register].u32 = arm9.GPr[DATA].u32;
                address += 4;
            }

            arm9.GPr[SP].u32 += (uint)(count * 4);

            if ((registers & 0x8000) != 0)
            {
                *arm9.CPSR = (*arm9.CPSR & ~T) | ((loadedPC & 1) != 0 ? T : 0);
                arm9.runState->Address = (loadedPC) & ((*arm9.CPSR & T) != 0 ? ~1u : ~3u);
            }

            return 0;
        }

        private static int _ASM_PUSH(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint registers = instruction.RegList;
            uint count = (uint)BitOperations.PopCount(registers);
            uint address = arm9.GPr[SP].u32 - count * 4;

            // SP moves once every store is made (a stopped store re-runs the instruction).
            for (int register = 0; register < 16; register++)
            {
                if ((registers & (1u << register)) == 0)
                    continue;

                arm9.GPr[DATA].u32 = arm9.GPr[register].u32;
                if (arm9.tlb.TLB_Write(address & ~3u, 32, arm9.GPr[DATA].u32) < 0) return -2;
                address += 4;
            }
            arm9.GPr[SP].u32 -= count * 4;

            return 0;
        }

        private static int _ASM_ROR(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            bool carry = (*arm9.CPSR & C) != 0;
            bool registerShift = instruction.Format == 28;
            uint value = arm9.GPr[registerShift ? instruction.Rd : instruction.Rn].u32;
            int amount = registerShift ? (int)(arm9.GPr[instruction.Rn].u32 & 255) : (int)instruction.Immediate;

            uint result = arm9.BarrelShift(value, 3, amount, registerShift, ref carry);

            *arm9.CPSR = (*arm9.CPSR & ~(N | Z | C)) | (result & N)
                            | (result == 0 ? Z : 0) | (carry ? C : 0);
            arm9.GPr[instruction.Rd].u32 = result;
            return 0;
        }

        private static int _ASM_RSB(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint first = arm9.GPr[instruction.Rn].u32;
            bool carry = (*arm9.CPSR & C) != 0;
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
                    uint operand = arm9.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(arm9.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = arm9.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                first = arm9.GPr[instruction.Rd].u32;
                second = arm9.GPr[instruction.Rn].u32;
            }

            uint result = second - first;
            if (flags && instruction.Rd != PC)
            {
                ulong sum = (ulong)(second) + (~first) + 1u;
                *arm9.CPSR = (*arm9.CPSR & ~(N | Z | C | V)) | (result & N)
                                | (result == 0 ? Z : 0) | (sum > uint.MaxValue ? C : 0)
                                | (((~((second) ^ (~first)) & ((second) ^ result)) >> 3) & V);
            }
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && arm9.SPSR != null)
                    arm9.SetStatus(*arm9.SPSR);
                arm9.runState->Address = (result) & ((*arm9.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
            {
                arm9.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_RSC(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint first = arm9.GPr[instruction.Rn].u32;
            bool carry = (*arm9.CPSR & C) != 0;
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
                    uint operand = arm9.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(arm9.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = arm9.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                first = arm9.GPr[instruction.Rd].u32;
                second = arm9.GPr[instruction.Rn].u32;
            }

            uint carryIn = (*arm9.CPSR & C) != 0 ? 1u : 0u;
            uint result = second - first - (1u - carryIn);
            if (flags && instruction.Rd != PC)
            {
                ulong sum = (ulong)(second) + (~first) + carryIn;
                *arm9.CPSR = (*arm9.CPSR & ~(N | Z | C | V)) | (result & N)
                                | (result == 0 ? Z : 0) | (sum > uint.MaxValue ? C : 0)
                                | (((~((second) ^ (~first)) & ((second) ^ result)) >> 3) & V);
            }
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && arm9.SPSR != null)
                    arm9.SetStatus(*arm9.SPSR);
                arm9.runState->Address = (result) & ((*arm9.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
            {
                arm9.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_SBC(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint first = arm9.GPr[instruction.Rn].u32;
            bool carry = (*arm9.CPSR & C) != 0;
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
                    uint operand = arm9.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(arm9.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = arm9.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                first = arm9.GPr[instruction.Rd].u32;
                second = arm9.GPr[instruction.Rn].u32;
            }

            uint carryIn = (*arm9.CPSR & C) != 0 ? 1u : 0u;
            uint result = first - second - (1u - carryIn);
            if (flags && instruction.Rd != PC)
            {
                ulong sum = (ulong)(first) + (~second) + carryIn;
                *arm9.CPSR = (*arm9.CPSR & ~(N | Z | C | V)) | (result & N)
                                | (result == 0 ? Z : 0) | (sum > uint.MaxValue ? C : 0)
                                | (((~((first) ^ (~second)) & ((first) ^ result)) >> 3) & V);
            }
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && arm9.SPSR != null)
                    arm9.SetStatus(*arm9.SPSR);
                arm9.runState->Address = (result) & ((*arm9.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
            {
                arm9.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_SMLAL(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            // SMLALxy uses the same opcode index as SMLAL, but selects signed halfwords.
            if ((instruction.Operand2 & 16) == 0)
            {
                int first = (short)(arm9.GPr[instruction.Rm].u32 >> ((instruction.Operand2 & 32) != 0 ? 16 : 0));
                int second = (short)(arm9.GPr[instruction.Rs].u32 >> ((instruction.Operand2 & 64) != 0 ? 16 : 0));
                ulong accumulated = unchecked((((ulong)arm9.GPr[instruction.Rn].u32 << 32) | arm9.GPr[instruction.Rd].u32) + (ulong)((long)first * second));
                arm9.GPr[instruction.Rd].u32 = (uint)accumulated;
                arm9.GPr[instruction.Rn].u32 = (uint)(accumulated >> 32);
                return 0;
            }
            uint b = arm9.GPr[instruction.Rs].u32;
            ulong result = (ulong)((long)(int)arm9.GPr[instruction.Rm].u32 * (int)b);
            result += ((ulong)arm9.GPr[instruction.Rn].u32 << 32) | arm9.GPr[instruction.Rd].u32;

            arm9.GPr[instruction.Rd].u32 = (uint)result;
            arm9.GPr[instruction.Rn].u32 = (uint)(result >> 32);
            if ((instruction.Raw32 & 0x100000) != 0)
                *arm9.CPSR = (*arm9.CPSR & ~(N | Z)) | ((uint)(result >> 32) & N) | (result == 0 ? Z : 0);

            return 0;
        }

        private static int _ASM_SMULL(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint b = arm9.GPr[instruction.Rs].u32;
            ulong result = (ulong)((long)(int)arm9.GPr[instruction.Rm].u32 * (int)b);

            arm9.GPr[instruction.Rd].u32 = (uint)result;
            arm9.GPr[instruction.Rn].u32 = (uint)(result >> 32);
            if ((instruction.Raw32 & 0x100000) != 0)
                *arm9.CPSR = (*arm9.CPSR & ~(N | Z)) | ((uint)(result >> 32) & N) | (result == 0 ? Z : 0);

            return 0;
        }

        private static int _ASM_STM(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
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
            uint original = arm9.GPr[baseRegister].u32;
            uint updated = ascending ? original + (uint)(count * 4) : original - (uint)(count * 4);
            uint address = ascending ? original + (before ? 4u : 0) : updated + (before ? 0 : 4u);

            int bank = (*arm9.CPSR & 31) switch
            {
                0x11 => 1, 0x12 => 2, 0x13 => 3, 0x17 => 4, 0x1B => 5, _ => 0
            };

            bool first = true;
            for (int register = 0; register < 16; register++)
            {
                if ((registers & (1u << register)) == 0)
                    continue;

                uint value = arm9.GPr[register].u32;
                if (userRegisters && (register == SP || register == LR) && bank != 0)
                    value = arm9.banked[register - SP];
                else if (userRegisters && register >= 8 && register <= 12 && bank == 1)
                    value = arm9.banked[18 + register - 8];
                if (register == PC)
                    value += instruction.Mode == 0 ? 4u : 2u;
                if (register == baseRegister && writeback && !first)
                    value = updated;
                arm9.GPr[DATA].u32 = value;
                if (arm9.tlb.TLB_Write(address & ~3u, 32, arm9.GPr[DATA].u32) < 0) return -2;

                first = false;
                address += 4;
            }

            if (writeback)
                arm9.GPr[baseRegister].u32 = updated;

            return 0;
        }

        private static int _ASM_STR(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint raw = instruction.Raw32;
            uint address = arm9.GPr[instruction.Rn].u32;
            uint updated = address;
            bool writeback = false;

            if (instruction.Mode != 0)
            {
                if (instruction.Format == 41)
                    address &= ~3u;
                address += instruction.Format == 42 ? arm9.GPr[instruction.Rm].u32 : instruction.Immediate;
            }
            else
            {
                uint offset;
                if (instruction.Index is ARM946ES.OpIndexes.ASM_LDRH or ARM946ES.OpIndexes.ASM_LDRSH or ARM946ES.OpIndexes.ASM_LDRSB or ARM946ES.OpIndexes.ASM_STRH)
                {
                    offset = (raw & 0x400000) != 0
                                    ? ((raw >> 4) & 0xf0) | (raw & 15)
                                    : arm9.GPr[instruction.Rm].u32;
                }
                else if ((raw & 0x2000000) == 0)
                {
                    offset = instruction.Immediate;
                }
                else
                {
                    bool carry = (*arm9.CPSR & C) != 0;
                    offset = arm9.BarrelShift(arm9.GPr[instruction.Rm].u32, (int)((raw >> 5) & 3), instruction.Shift, false, ref carry);
                }

                updated = (raw & 0x800000) != 0 ? address + offset : address - offset;
                writeback = (raw & 0x1000000) == 0 || (raw & 0x200000) != 0;
                if ((raw & 0x1000000) != 0)
                    address = updated;
            }
            arm9.GPr[DATA].u32 = arm9.GPr[instruction.Rd].u32 + (instruction.Rd == PC ? 4u : 0);
            if (arm9.tlb.TLB_Write(address, 32, arm9.GPr[DATA].u32) < 0) return -2;
            if (writeback)
                arm9.GPr[instruction.Rn].u32 = updated;

            return 0;
        }

        private static int _ASM_STRB(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint raw = instruction.Raw32;
            uint address = arm9.GPr[instruction.Rn].u32;
            uint updated = address;
            bool writeback = false;

            if (instruction.Mode != 0)
            {
                if (instruction.Format == 41)
                    address &= ~3u;
                address += instruction.Format == 42 ? arm9.GPr[instruction.Rm].u32 : instruction.Immediate;
            }
            else
            {
                uint offset;
                if (instruction.Index is ARM946ES.OpIndexes.ASM_LDRH or ARM946ES.OpIndexes.ASM_LDRSH or ARM946ES.OpIndexes.ASM_LDRSB or ARM946ES.OpIndexes.ASM_STRH)
                {
                    offset = (raw & 0x400000) != 0
                                    ? ((raw >> 4) & 0xf0) | (raw & 15)
                                    : arm9.GPr[instruction.Rm].u32;
                }
                else if ((raw & 0x2000000) == 0)
                {
                    offset = instruction.Immediate;
                }
                else
                {
                    bool carry = (*arm9.CPSR & C) != 0;
                    offset = arm9.BarrelShift(arm9.GPr[instruction.Rm].u32, (int)((raw >> 5) & 3), instruction.Shift, false, ref carry);
                }

                updated = (raw & 0x800000) != 0 ? address + offset : address - offset;
                writeback = (raw & 0x1000000) == 0 || (raw & 0x200000) != 0;
                if ((raw & 0x1000000) != 0)
                    address = updated;
            }
            arm9.GPr[DATA].u32 = arm9.GPr[instruction.Rd].u32 + (instruction.Rd == PC ? 4u : 0);
            if (arm9.tlb.TLB_Write(address, 8, arm9.GPr[DATA].u32) < 0) return -2;
            if (writeback)
                arm9.GPr[instruction.Rn].u32 = updated;

            return 0;
        }

        private static int _ASM_STRH(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint raw = instruction.Raw32;
            uint address = arm9.GPr[instruction.Rn].u32;
            uint updated = address;
            bool writeback = false;

            if (instruction.Mode != 0)
            {
                if (instruction.Format == 41)
                    address &= ~3u;
                address += instruction.Format == 42 ? arm9.GPr[instruction.Rm].u32 : instruction.Immediate;
            }
            else
            {
                uint offset;
                if (instruction.Index is ARM946ES.OpIndexes.ASM_LDRH or ARM946ES.OpIndexes.ASM_LDRSH or ARM946ES.OpIndexes.ASM_LDRSB or ARM946ES.OpIndexes.ASM_STRH)
                {
                    offset = (raw & 0x400000) != 0
                                    ? ((raw >> 4) & 0xf0) | (raw & 15)
                                    : arm9.GPr[instruction.Rm].u32;
                }
                else if ((raw & 0x2000000) == 0)
                {
                    offset = instruction.Immediate;
                }
                else
                {
                    bool carry = (*arm9.CPSR & C) != 0;
                    offset = arm9.BarrelShift(arm9.GPr[instruction.Rm].u32, (int)((raw >> 5) & 3), instruction.Shift, false, ref carry);
                }

                updated = (raw & 0x800000) != 0 ? address + offset : address - offset;
                writeback = (raw & 0x1000000) == 0 || (raw & 0x200000) != 0;
                if ((raw & 0x1000000) != 0)
                    address = updated;
            }
            arm9.GPr[DATA].u32 = arm9.GPr[instruction.Rd].u32 + (instruction.Rd == PC ? 4u : 0);
            if (arm9.tlb.TLB_Write(address, 16, arm9.GPr[DATA].u32) < 0) return -2;
            if (writeback)
                arm9.GPr[instruction.Rn].u32 = updated;

            return 0;
        }

        private static int _ASM_SUB(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint first = arm9.GPr[instruction.Rn].u32;
            bool carry = (*arm9.CPSR & C) != 0;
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
                    uint operand = arm9.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(arm9.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = arm9.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                if (instruction.Format == 27)
                {
                    second = (instruction.Flags & 2) != 0 ? instruction.Immediate : arm9.GPr[instruction.Rm].u32;
                }
                else if (instruction.Format == 39)
                {
                    first = arm9.GPr[instruction.Rd].u32;
                    second = instruction.Immediate;
                }
                else if (instruction.Format == 44)
                {
                    first = arm9.GPr[SP].u32;
                    second = instruction.Immediate;
                    flags = false;
                }
                else
                {
                    first = arm9.GPr[instruction.Rd].u32;
                    second = arm9.GPr[instruction.Rn].u32;
                }
            }

            uint result = first - second;
            if (flags && instruction.Rd != PC)
            {
                ulong sum = (ulong)(first) + (~second) + 1u;
                *arm9.CPSR = (*arm9.CPSR & ~(N | Z | C | V)) | (result & N)
                                | (result == 0 ? Z : 0) | (sum > uint.MaxValue ? C : 0)
                                | (((~((first) ^ (~second)) & ((first) ^ result)) >> 3) & V);
            }
            if (instruction.Rd == PC)
            {
                if (flags && instruction.Mode == 0 && arm9.SPSR != null)
                    arm9.SetStatus(*arm9.SPSR);
                arm9.runState->Address = (result) & ((*arm9.CPSR & T) != 0 ? ~1u : ~3u);
            }
            else
            {
                arm9.GPr[instruction.Rd].u32 = result;
            }
            return 0;
        }

        private static int _ASM_SWI(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint oldStatus = *arm9.CPSR;
            arm9.SetStatus((oldStatus & ~(31u | T)) | 0x13u | I);
            *arm9.SPSR = oldStatus;
            arm9.GPr[LR].u32 = arm9.runState->Address;
            arm9.runState->Address = arm9.VectorBase + 8;

            return 0;
        }

        private static int _ASM_SWP(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint address = arm9.GPr[instruction.Rn].u32;
            arm9.GPr[TMP].u32 = arm9.GPr[instruction.Rm].u32;
            if (arm9.tlb.TLB_Read(address, 32, out arm9.GPr[DATA].u32) < 0) return -2;
            if (arm9.tlb.TLB_Write(address, 32, arm9.GPr[TMP].u32) < 0) return -2;
            arm9.GPr[instruction.Rd].u32 = arm9.GPr[DATA].u32;

            return 0;
        }

        private static int _ASM_SWPB(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint address = arm9.GPr[instruction.Rn].u32;
            arm9.GPr[TMP].u32 = arm9.GPr[instruction.Rm].u32;
            if (arm9.tlb.TLB_Read(address, 8, out arm9.GPr[DATA].u32) < 0) return -2;
            if (arm9.tlb.TLB_Write(address, 8, arm9.GPr[TMP].u32) < 0) return -2;
            arm9.GPr[instruction.Rd].u32 = arm9.GPr[DATA].u32;

            return 0;
        }

        private static int _ASM_TEQ(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint first = arm9.GPr[instruction.Rn].u32;
            bool carry = (*arm9.CPSR & C) != 0;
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
                    uint operand = arm9.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(arm9.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = arm9.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                first = arm9.GPr[instruction.Rd].u32;
                second = arm9.GPr[instruction.Rn].u32;
            }

            uint result = first ^ second;
            *arm9.CPSR = (*arm9.CPSR & ~(N | Z | C)) | (result & N)
                            | (result == 0 ? Z : 0) | (carry ? C : 0);
            return 0;
        }

        private static int _ASM_TST(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint first = arm9.GPr[instruction.Rn].u32;
            bool carry = (*arm9.CPSR & C) != 0;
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
                    uint operand = arm9.GPr[instruction.Rm].u32;
                    if (registerShift)
                    {
                        if (instruction.Rm == PC)
                            operand += 4;
                    }

                    int amount = registerShift ? (int)(arm9.GPr[instruction.Rs].u32 & 255) : instruction.Shift;
                    second = arm9.BarrelShift(operand, (int)((raw >> 5) & 3), amount, registerShift, ref carry);
                }
                if ((instruction.Raw32 & 0x02000010) == 0x10 && instruction.Rn == PC)
                    first += 4;
            }
            else
            {
                first = arm9.GPr[instruction.Rd].u32;
                second = arm9.GPr[instruction.Rn].u32;
            }

            uint result = first & second;
            *arm9.CPSR = (*arm9.CPSR & ~(N | Z | C)) | (result & N)
                            | (result == 0 ? Z : 0) | (carry ? C : 0);
            return 0;
        }

        private static int _ASM_UMLAL(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint b = arm9.GPr[instruction.Rs].u32;
            ulong result = (ulong)arm9.GPr[instruction.Rm].u32 * b;
            result += ((ulong)arm9.GPr[instruction.Rn].u32 << 32) | arm9.GPr[instruction.Rd].u32;

            arm9.GPr[instruction.Rd].u32 = (uint)result;
            arm9.GPr[instruction.Rn].u32 = (uint)(result >> 32);
            if ((instruction.Raw32 & 0x100000) != 0)
                *arm9.CPSR = (*arm9.CPSR & ~(N | Z)) | ((uint)(result >> 32) & N) | (result == 0 ? Z : 0);

            return 0;
        }

        private static int _ASM_UMULL(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint b = arm9.GPr[instruction.Rs].u32;
            ulong result = (ulong)arm9.GPr[instruction.Rm].u32 * b;

            arm9.GPr[instruction.Rd].u32 = (uint)result;
            arm9.GPr[instruction.Rn].u32 = (uint)(result >> 32);
            if ((instruction.Raw32 & 0x100000) != 0)
                *arm9.CPSR = (*arm9.CPSR & ~(N | Z)) | ((uint)(result >> 32) & N) | (result == 0 ? Z : 0);

            return 0;
        }
        private static int _ASM_CLZ(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            arm9.GPr[instruction.Rd].u32 = (uint)BitOperations.LeadingZeroCount(arm9.GPr[instruction.Rm].u32);
            return 0;
        }

        private static int _ASM_BLX(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint target;
            if (instruction.Mode == 0 && instruction.Condition == 15)
            {
                target = arm9.GPr[PC].u32 + (uint)((int)(instruction.AddressOffset << 8) >> 6) + ((instruction.Raw32 >> 23) & 2u);
                arm9.GPr[LR].u32 = arm9.runState->Address;
                *arm9.CPSR |= T;
            }
            else if (instruction.Mode != 0 && (instruction.Raw32 & 0xF800) == 0xE800)
            {
                target = arm9.GPr[LR].u32 + instruction.Immediate;
                arm9.GPr[LR].u32 = arm9.runState->Address | 1;
                *arm9.CPSR &= ~T;
            }
            else
            {
                target = arm9.GPr[instruction.Mode == 0 ? instruction.Rm : instruction.Rn].u32;
                arm9.GPr[LR].u32 = arm9.runState->Address | (instruction.Mode == 0 ? 0u : 1u);
                *arm9.CPSR = (*arm9.CPSR & ~T) | ((target & 1) != 0 ? T : 0);
            }
            arm9.runState->Address = target & ((*arm9.CPSR & T) != 0 ? ~1u : ~3u);
            return 0;
        }

        private static int _ASM_SMUL(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            int first = (short)(arm9.GPr[instruction.Rm].u32 >> ((instruction.Operand2 & 32) != 0 ? 16 : 0));
            int second = (short)(arm9.GPr[instruction.Rs].u32 >> ((instruction.Operand2 & 64) != 0 ? 16 : 0));
            arm9.GPr[instruction.Rn].s32 = first * second;
            return 0;
        }

        private static int _ASM_SMLA(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            int first = (short)(arm9.GPr[instruction.Rm].u32 >> ((instruction.Operand2 & 32) != 0 ? 16 : 0));
            int second = (short)(arm9.GPr[instruction.Rs].u32 >> ((instruction.Operand2 & 64) != 0 ? 16 : 0));
            long result = (long)first * second + arm9.GPr[instruction.Rd].s32;
            if (result > int.MaxValue || result < int.MinValue) *arm9.CPSR |= Q;
            arm9.GPr[instruction.Rn].s32 = unchecked((int)result);
            return 0;
        }

        private static int _ASM_SMULW(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            int second = (short)(arm9.GPr[instruction.Rs].u32 >> ((instruction.Operand2 & 64) != 0 ? 16 : 0));
            arm9.GPr[instruction.Rn].s32 = (int)(((long)arm9.GPr[instruction.Rm].s32 * second) >> 16);
            return 0;
        }

        private static int _ASM_SMLAW(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            int second = (short)(arm9.GPr[instruction.Rs].u32 >> ((instruction.Operand2 & 64) != 0 ? 16 : 0));
            long result = (((long)arm9.GPr[instruction.Rm].s32 * second) >> 16) + arm9.GPr[instruction.Rd].s32;
            if (result > int.MaxValue || result < int.MinValue) *arm9.CPSR |= Q;
            arm9.GPr[instruction.Rn].s32 = unchecked((int)result);
            return 0;
        }

        private static int _ASM_QADD(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            long second = arm9.GPr[instruction.Rn].s32;
            long result = (long)arm9.GPr[instruction.Rm].s32 + second;
            if (result > int.MaxValue || result < int.MinValue) *arm9.CPSR |= Q;
            arm9.GPr[instruction.Rd].s32 = (int)Math.Clamp(result, int.MinValue, int.MaxValue);
            return 0;
        }

        private static int _ASM_QSUB(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            long second = arm9.GPr[instruction.Rn].s32;
            long result = (long)arm9.GPr[instruction.Rm].s32 - second;
            if (result > int.MaxValue || result < int.MinValue) *arm9.CPSR |= Q;
            arm9.GPr[instruction.Rd].s32 = (int)Math.Clamp(result, int.MinValue, int.MaxValue);
            return 0;
        }

        private static int _ASM_QDADD(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            long second = (long)arm9.GPr[instruction.Rn].s32 * 2;
            if (second > int.MaxValue || second < int.MinValue) *arm9.CPSR |= Q;
            second = Math.Clamp(second, int.MinValue, int.MaxValue);
            long result = (long)arm9.GPr[instruction.Rm].s32 + second;
            if (result > int.MaxValue || result < int.MinValue) *arm9.CPSR |= Q;
            arm9.GPr[instruction.Rd].s32 = (int)Math.Clamp(result, int.MinValue, int.MaxValue);
            return 0;
        }

        private static int _ASM_QDSUB(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            long second = (long)arm9.GPr[instruction.Rn].s32 * 2;
            if (second > int.MaxValue || second < int.MinValue) *arm9.CPSR |= Q;
            second = Math.Clamp(second, int.MinValue, int.MaxValue);
            long result = (long)arm9.GPr[instruction.Rm].s32 - second;
            if (result > int.MaxValue || result < int.MinValue) *arm9.CPSR |= Q;
            arm9.GPr[instruction.Rd].s32 = (int)Math.Clamp(result, int.MinValue, int.MaxValue);
            return 0;
        }

        private static int _ASM_LDRD(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint address = arm9.GPr[instruction.Rn].u32;
            uint offset = (instruction.Flags & 4) != 0
                ? ((instruction.Operand2 >> 4) & 0xF0) | (instruction.Operand2 & 15)
                : arm9.GPr[instruction.Rm].u32;
            uint updated = (instruction.Flags & 8) != 0 ? address + offset : address - offset;
            bool pre = (instruction.Flags & 16) != 0;
            if (pre) address = updated;
            // The NDS ARM9 transfers the pair as two aligned 32-bit bus accesses.
            address &= ~3u;
            int result = arm9.tlb.TLB_Read(address, 32, out uint low);
            if (result < 0) return result;
            result = arm9.tlb.TLB_Read(address + 4, 32, out uint high);
            if (result < 0) return result;
            arm9.GPr[instruction.Rd].u32 = low;
            arm9.GPr[instruction.Rd + 1].u32 = high;
            if (!pre || (instruction.Flags & 2) != 0) arm9.GPr[instruction.Rn].u32 = updated;
            return 0;
        }

        private static int _ASM_STRD(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            uint address = arm9.GPr[instruction.Rn].u32;
            uint offset = (instruction.Flags & 4) != 0
                ? ((instruction.Operand2 >> 4) & 0xF0) | (instruction.Operand2 & 15)
                : arm9.GPr[instruction.Rm].u32;
            uint updated = (instruction.Flags & 8) != 0 ? address + offset : address - offset;
            bool pre = (instruction.Flags & 16) != 0;
            if (pre) address = updated;
            // The NDS ARM9 transfers the pair as two aligned 32-bit bus accesses.
            address &= ~3u;
            int result = arm9.tlb.TLB_Write(address, 32, arm9.GPr[instruction.Rd].u32);
            if (result < 0) return result;
            result = arm9.tlb.TLB_Write(address + 4, 32, arm9.GPr[instruction.Rd + 1].u32);
            if (result < 0) return result;
            if (!pre || (instruction.Flags & 2) != 0) arm9.GPr[instruction.Rn].u32 = updated;
            return 0;
        }

        private static int _ASM_BKPT(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            // With external debug entry disabled, BKPT takes the Prefetch Abort vector.
            uint oldStatus = *arm9.CPSR;
            arm9.SetStatus((oldStatus & ~(31u | T)) | 0x17u | I);
            *arm9.SPSR = oldStatus;
            arm9.GPr[LR].u32 = arm9.runState->Address - instruction.Width + 4u;
            arm9.runState->Address = arm9.VectorBase + 0x0C;
            return 0;
        }

        private static int _ASM_PLD(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            // PLD is a memory-system hint and does not change architectural registers.
            return 0;
        }
    }
}
