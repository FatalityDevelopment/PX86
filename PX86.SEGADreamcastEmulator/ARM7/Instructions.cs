using System.Numerics;
using ISA = PX86.ARMv3;

namespace PX86.SEGADreamcastEmulator.ARM7
{
    public unsafe partial class ARM7
    {
        private static int _ASM_AND(ARM7 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint raw = i.Raw32;
            uint cpsr = *cpu.CPSR;
            uint shiftCarry = (cpsr >> 29) & 1;
            uint second;
            if ((raw & 0x02000000u) != 0)
            {
                int rotation = (int)((raw >> 8) & 15) * 2;
                second = BitOperations.RotateRight(raw & 0xFF, rotation);
                if (rotation != 0) shiftCarry = second >> 31;
            }
            else if ((raw & 0x10u) == 0)
            {
                uint rm = r[i.Rm].u32;
                int amount = i.Shift;
                switch ((raw >> 5) & 3)
                {
                    case 0:
                        if (amount == 0) second = rm;
                        else { shiftCarry = (rm >> (32 - amount)) & 1; second = rm << amount; }
                        break;
                    case 1:
                        if (amount == 0) { shiftCarry = rm >> 31; second = 0; }
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = rm >> amount; }
                        break;
                    case 2:
                        if (amount == 0) { shiftCarry = rm >> 31; second = (uint)((int)rm >> 31); }
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = (uint)((int)rm >> amount); }
                        break;
                    default:
                        if (amount == 0) { second = (((cpsr >> 29) & 1) << 31) | (rm >> 1); shiftCarry = rm & 1; } // RRX
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = BitOperations.RotateRight(rm, amount); }
                        break;
                }
            }
            else
            {
                // Register-specified shifts see R15 as the opcode address + 12.
                uint rm = i.Rm == PC ? r[PC].u32 + 4 : r[i.Rm].u32;
                int amount = (int)((i.Rs == PC ? r[PC].u32 + 4 : r[i.Rs].u32) & 0xFF);
                if (amount == 0) second = rm;
                else
                {
                    switch ((raw >> 5) & 3)
                    {
                        case 0:
                            if (amount < 32) { shiftCarry = (rm >> (32 - amount)) & 1; second = rm << amount; }
                            else { shiftCarry = amount == 32 ? rm & 1 : 0; second = 0; }
                            break;
                        case 1:
                            if (amount < 32) { shiftCarry = (rm >> (amount - 1)) & 1; second = rm >> amount; }
                            else { shiftCarry = amount == 32 ? rm >> 31 : 0; second = 0; }
                            break;
                        case 2:
                            if (amount < 32) { shiftCarry = (rm >> (amount - 1)) & 1; second = (uint)((int)rm >> amount); }
                            else { shiftCarry = rm >> 31; second = (uint)((int)rm >> 31); }
                            break;
                        default:
                            amount &= 31;
                            if (amount == 0) { shiftCarry = rm >> 31; second = rm; }
                            else { shiftCarry = (rm >> (amount - 1)) & 1; second = BitOperations.RotateRight(rm, amount); }
                            break;
                    }
                }
            }
            uint first = i.Rn == PC && (raw & 0x02000010u) == 0x10u ? r[PC].u32 + 4 : r[i.Rn].u32;
            uint result = first & second;
            if (i.Rd == PC)
            {
                r[PC].u32 = result & ~3u;
                cpu.runState->Branched = 1;
                // S with R15: restore CPSR from the mode's SPSR.
                if ((raw & 0x00100000u) != 0 && cpu.SPSR != null) cpu.SetStatus(*cpu.SPSR);
                return 0;
            }
            r[i.Rd].u32 = result;
            if ((raw & 0x00100000u) != 0)
            {
                cpsr = (cpsr & ~(N | Z | C)) | (result & N) | (result == 0 ? Z : 0u) | (shiftCarry << 29);
                *cpu.CPSR = cpsr;
            }
            return 0;
        }

        private static int _ASM_EOR(ARM7 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint raw = i.Raw32;
            uint cpsr = *cpu.CPSR;
            uint shiftCarry = (cpsr >> 29) & 1;
            uint second;
            if ((raw & 0x02000000u) != 0)
            {
                int rotation = (int)((raw >> 8) & 15) * 2;
                second = BitOperations.RotateRight(raw & 0xFF, rotation);
                if (rotation != 0) shiftCarry = second >> 31;
            }
            else if ((raw & 0x10u) == 0)
            {
                uint rm = r[i.Rm].u32;
                int amount = i.Shift;
                switch ((raw >> 5) & 3)
                {
                    case 0:
                        if (amount == 0) second = rm;
                        else { shiftCarry = (rm >> (32 - amount)) & 1; second = rm << amount; }
                        break;
                    case 1:
                        if (amount == 0) { shiftCarry = rm >> 31; second = 0; }
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = rm >> amount; }
                        break;
                    case 2:
                        if (amount == 0) { shiftCarry = rm >> 31; second = (uint)((int)rm >> 31); }
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = (uint)((int)rm >> amount); }
                        break;
                    default:
                        if (amount == 0) { second = (((cpsr >> 29) & 1) << 31) | (rm >> 1); shiftCarry = rm & 1; } // RRX
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = BitOperations.RotateRight(rm, amount); }
                        break;
                }
            }
            else
            {
                // Register-specified shifts see R15 as the opcode address + 12.
                uint rm = i.Rm == PC ? r[PC].u32 + 4 : r[i.Rm].u32;
                int amount = (int)((i.Rs == PC ? r[PC].u32 + 4 : r[i.Rs].u32) & 0xFF);
                if (amount == 0) second = rm;
                else
                {
                    switch ((raw >> 5) & 3)
                    {
                        case 0:
                            if (amount < 32) { shiftCarry = (rm >> (32 - amount)) & 1; second = rm << amount; }
                            else { shiftCarry = amount == 32 ? rm & 1 : 0; second = 0; }
                            break;
                        case 1:
                            if (amount < 32) { shiftCarry = (rm >> (amount - 1)) & 1; second = rm >> amount; }
                            else { shiftCarry = amount == 32 ? rm >> 31 : 0; second = 0; }
                            break;
                        case 2:
                            if (amount < 32) { shiftCarry = (rm >> (amount - 1)) & 1; second = (uint)((int)rm >> amount); }
                            else { shiftCarry = rm >> 31; second = (uint)((int)rm >> 31); }
                            break;
                        default:
                            amount &= 31;
                            if (amount == 0) { shiftCarry = rm >> 31; second = rm; }
                            else { shiftCarry = (rm >> (amount - 1)) & 1; second = BitOperations.RotateRight(rm, amount); }
                            break;
                    }
                }
            }
            uint first = i.Rn == PC && (raw & 0x02000010u) == 0x10u ? r[PC].u32 + 4 : r[i.Rn].u32;
            uint result = first ^ second;
            if (i.Rd == PC)
            {
                r[PC].u32 = result & ~3u;
                cpu.runState->Branched = 1;
                // S with R15: restore CPSR from the mode's SPSR.
                if ((raw & 0x00100000u) != 0 && cpu.SPSR != null) cpu.SetStatus(*cpu.SPSR);
                return 0;
            }
            r[i.Rd].u32 = result;
            if ((raw & 0x00100000u) != 0)
            {
                cpsr = (cpsr & ~(N | Z | C)) | (result & N) | (result == 0 ? Z : 0u) | (shiftCarry << 29);
                *cpu.CPSR = cpsr;
            }
            return 0;
        }

        private static int _ASM_ORR(ARM7 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint raw = i.Raw32;
            uint cpsr = *cpu.CPSR;
            uint shiftCarry = (cpsr >> 29) & 1;
            uint second;
            if ((raw & 0x02000000u) != 0)
            {
                int rotation = (int)((raw >> 8) & 15) * 2;
                second = BitOperations.RotateRight(raw & 0xFF, rotation);
                if (rotation != 0) shiftCarry = second >> 31;
            }
            else if ((raw & 0x10u) == 0)
            {
                uint rm = r[i.Rm].u32;
                int amount = i.Shift;
                switch ((raw >> 5) & 3)
                {
                    case 0:
                        if (amount == 0) second = rm;
                        else { shiftCarry = (rm >> (32 - amount)) & 1; second = rm << amount; }
                        break;
                    case 1:
                        if (amount == 0) { shiftCarry = rm >> 31; second = 0; }
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = rm >> amount; }
                        break;
                    case 2:
                        if (amount == 0) { shiftCarry = rm >> 31; second = (uint)((int)rm >> 31); }
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = (uint)((int)rm >> amount); }
                        break;
                    default:
                        if (amount == 0) { second = (((cpsr >> 29) & 1) << 31) | (rm >> 1); shiftCarry = rm & 1; } // RRX
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = BitOperations.RotateRight(rm, amount); }
                        break;
                }
            }
            else
            {
                // Register-specified shifts see R15 as the opcode address + 12.
                uint rm = i.Rm == PC ? r[PC].u32 + 4 : r[i.Rm].u32;
                int amount = (int)((i.Rs == PC ? r[PC].u32 + 4 : r[i.Rs].u32) & 0xFF);
                if (amount == 0) second = rm;
                else
                {
                    switch ((raw >> 5) & 3)
                    {
                        case 0:
                            if (amount < 32) { shiftCarry = (rm >> (32 - amount)) & 1; second = rm << amount; }
                            else { shiftCarry = amount == 32 ? rm & 1 : 0; second = 0; }
                            break;
                        case 1:
                            if (amount < 32) { shiftCarry = (rm >> (amount - 1)) & 1; second = rm >> amount; }
                            else { shiftCarry = amount == 32 ? rm >> 31 : 0; second = 0; }
                            break;
                        case 2:
                            if (amount < 32) { shiftCarry = (rm >> (amount - 1)) & 1; second = (uint)((int)rm >> amount); }
                            else { shiftCarry = rm >> 31; second = (uint)((int)rm >> 31); }
                            break;
                        default:
                            amount &= 31;
                            if (amount == 0) { shiftCarry = rm >> 31; second = rm; }
                            else { shiftCarry = (rm >> (amount - 1)) & 1; second = BitOperations.RotateRight(rm, amount); }
                            break;
                    }
                }
            }
            uint first = i.Rn == PC && (raw & 0x02000010u) == 0x10u ? r[PC].u32 + 4 : r[i.Rn].u32;
            uint result = first | second;
            if (i.Rd == PC)
            {
                r[PC].u32 = result & ~3u;
                cpu.runState->Branched = 1;
                // S with R15: restore CPSR from the mode's SPSR.
                if ((raw & 0x00100000u) != 0 && cpu.SPSR != null) cpu.SetStatus(*cpu.SPSR);
                return 0;
            }
            r[i.Rd].u32 = result;
            if ((raw & 0x00100000u) != 0)
            {
                cpsr = (cpsr & ~(N | Z | C)) | (result & N) | (result == 0 ? Z : 0u) | (shiftCarry << 29);
                *cpu.CPSR = cpsr;
            }
            return 0;
        }

        private static int _ASM_BIC(ARM7 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint raw = i.Raw32;
            uint cpsr = *cpu.CPSR;
            uint shiftCarry = (cpsr >> 29) & 1;
            uint second;
            if ((raw & 0x02000000u) != 0)
            {
                int rotation = (int)((raw >> 8) & 15) * 2;
                second = BitOperations.RotateRight(raw & 0xFF, rotation);
                if (rotation != 0) shiftCarry = second >> 31;
            }
            else if ((raw & 0x10u) == 0)
            {
                uint rm = r[i.Rm].u32;
                int amount = i.Shift;
                switch ((raw >> 5) & 3)
                {
                    case 0:
                        if (amount == 0) second = rm;
                        else { shiftCarry = (rm >> (32 - amount)) & 1; second = rm << amount; }
                        break;
                    case 1:
                        if (amount == 0) { shiftCarry = rm >> 31; second = 0; }
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = rm >> amount; }
                        break;
                    case 2:
                        if (amount == 0) { shiftCarry = rm >> 31; second = (uint)((int)rm >> 31); }
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = (uint)((int)rm >> amount); }
                        break;
                    default:
                        if (amount == 0) { second = (((cpsr >> 29) & 1) << 31) | (rm >> 1); shiftCarry = rm & 1; } // RRX
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = BitOperations.RotateRight(rm, amount); }
                        break;
                }
            }
            else
            {
                // Register-specified shifts see R15 as the opcode address + 12.
                uint rm = i.Rm == PC ? r[PC].u32 + 4 : r[i.Rm].u32;
                int amount = (int)((i.Rs == PC ? r[PC].u32 + 4 : r[i.Rs].u32) & 0xFF);
                if (amount == 0) second = rm;
                else
                {
                    switch ((raw >> 5) & 3)
                    {
                        case 0:
                            if (amount < 32) { shiftCarry = (rm >> (32 - amount)) & 1; second = rm << amount; }
                            else { shiftCarry = amount == 32 ? rm & 1 : 0; second = 0; }
                            break;
                        case 1:
                            if (amount < 32) { shiftCarry = (rm >> (amount - 1)) & 1; second = rm >> amount; }
                            else { shiftCarry = amount == 32 ? rm >> 31 : 0; second = 0; }
                            break;
                        case 2:
                            if (amount < 32) { shiftCarry = (rm >> (amount - 1)) & 1; second = (uint)((int)rm >> amount); }
                            else { shiftCarry = rm >> 31; second = (uint)((int)rm >> 31); }
                            break;
                        default:
                            amount &= 31;
                            if (amount == 0) { shiftCarry = rm >> 31; second = rm; }
                            else { shiftCarry = (rm >> (amount - 1)) & 1; second = BitOperations.RotateRight(rm, amount); }
                            break;
                    }
                }
            }
            uint first = i.Rn == PC && (raw & 0x02000010u) == 0x10u ? r[PC].u32 + 4 : r[i.Rn].u32;
            uint result = first & ~second;
            if (i.Rd == PC)
            {
                r[PC].u32 = result & ~3u;
                cpu.runState->Branched = 1;
                // S with R15: restore CPSR from the mode's SPSR.
                if ((raw & 0x00100000u) != 0 && cpu.SPSR != null) cpu.SetStatus(*cpu.SPSR);
                return 0;
            }
            r[i.Rd].u32 = result;
            if ((raw & 0x00100000u) != 0)
            {
                cpsr = (cpsr & ~(N | Z | C)) | (result & N) | (result == 0 ? Z : 0u) | (shiftCarry << 29);
                *cpu.CPSR = cpsr;
            }
            return 0;
        }

        private static int _ASM_MOV(ARM7 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint raw = i.Raw32;
            uint cpsr = *cpu.CPSR;
            uint shiftCarry = (cpsr >> 29) & 1;
            uint second;
            if ((raw & 0x02000000u) != 0)
            {
                int rotation = (int)((raw >> 8) & 15) * 2;
                second = BitOperations.RotateRight(raw & 0xFF, rotation);
                if (rotation != 0) shiftCarry = second >> 31;
            }
            else if ((raw & 0x10u) == 0)
            {
                uint rm = r[i.Rm].u32;
                int amount = i.Shift;
                switch ((raw >> 5) & 3)
                {
                    case 0:
                        if (amount == 0) second = rm;
                        else { shiftCarry = (rm >> (32 - amount)) & 1; second = rm << amount; }
                        break;
                    case 1:
                        if (amount == 0) { shiftCarry = rm >> 31; second = 0; }
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = rm >> amount; }
                        break;
                    case 2:
                        if (amount == 0) { shiftCarry = rm >> 31; second = (uint)((int)rm >> 31); }
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = (uint)((int)rm >> amount); }
                        break;
                    default:
                        if (amount == 0) { second = (((cpsr >> 29) & 1) << 31) | (rm >> 1); shiftCarry = rm & 1; } // RRX
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = BitOperations.RotateRight(rm, amount); }
                        break;
                }
            }
            else
            {
                // Register-specified shifts see R15 as the opcode address + 12.
                uint rm = i.Rm == PC ? r[PC].u32 + 4 : r[i.Rm].u32;
                int amount = (int)((i.Rs == PC ? r[PC].u32 + 4 : r[i.Rs].u32) & 0xFF);
                if (amount == 0) second = rm;
                else
                {
                    switch ((raw >> 5) & 3)
                    {
                        case 0:
                            if (amount < 32) { shiftCarry = (rm >> (32 - amount)) & 1; second = rm << amount; }
                            else { shiftCarry = amount == 32 ? rm & 1 : 0; second = 0; }
                            break;
                        case 1:
                            if (amount < 32) { shiftCarry = (rm >> (amount - 1)) & 1; second = rm >> amount; }
                            else { shiftCarry = amount == 32 ? rm >> 31 : 0; second = 0; }
                            break;
                        case 2:
                            if (amount < 32) { shiftCarry = (rm >> (amount - 1)) & 1; second = (uint)((int)rm >> amount); }
                            else { shiftCarry = rm >> 31; second = (uint)((int)rm >> 31); }
                            break;
                        default:
                            amount &= 31;
                            if (amount == 0) { shiftCarry = rm >> 31; second = rm; }
                            else { shiftCarry = (rm >> (amount - 1)) & 1; second = BitOperations.RotateRight(rm, amount); }
                            break;
                    }
                }
            }
            uint result = second;
            if (i.Rd == PC)
            {
                r[PC].u32 = result & ~3u;
                cpu.runState->Branched = 1;
                // S with R15: restore CPSR from the mode's SPSR.
                if ((raw & 0x00100000u) != 0 && cpu.SPSR != null) cpu.SetStatus(*cpu.SPSR);
                return 0;
            }
            r[i.Rd].u32 = result;
            if ((raw & 0x00100000u) != 0)
            {
                cpsr = (cpsr & ~(N | Z | C)) | (result & N) | (result == 0 ? Z : 0u) | (shiftCarry << 29);
                *cpu.CPSR = cpsr;
            }
            return 0;
        }

        private static int _ASM_MVN(ARM7 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint raw = i.Raw32;
            uint cpsr = *cpu.CPSR;
            uint shiftCarry = (cpsr >> 29) & 1;
            uint second;
            if ((raw & 0x02000000u) != 0)
            {
                int rotation = (int)((raw >> 8) & 15) * 2;
                second = BitOperations.RotateRight(raw & 0xFF, rotation);
                if (rotation != 0) shiftCarry = second >> 31;
            }
            else if ((raw & 0x10u) == 0)
            {
                uint rm = r[i.Rm].u32;
                int amount = i.Shift;
                switch ((raw >> 5) & 3)
                {
                    case 0:
                        if (amount == 0) second = rm;
                        else { shiftCarry = (rm >> (32 - amount)) & 1; second = rm << amount; }
                        break;
                    case 1:
                        if (amount == 0) { shiftCarry = rm >> 31; second = 0; }
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = rm >> amount; }
                        break;
                    case 2:
                        if (amount == 0) { shiftCarry = rm >> 31; second = (uint)((int)rm >> 31); }
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = (uint)((int)rm >> amount); }
                        break;
                    default:
                        if (amount == 0) { second = (((cpsr >> 29) & 1) << 31) | (rm >> 1); shiftCarry = rm & 1; } // RRX
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = BitOperations.RotateRight(rm, amount); }
                        break;
                }
            }
            else
            {
                // Register-specified shifts see R15 as the opcode address + 12.
                uint rm = i.Rm == PC ? r[PC].u32 + 4 : r[i.Rm].u32;
                int amount = (int)((i.Rs == PC ? r[PC].u32 + 4 : r[i.Rs].u32) & 0xFF);
                if (amount == 0) second = rm;
                else
                {
                    switch ((raw >> 5) & 3)
                    {
                        case 0:
                            if (amount < 32) { shiftCarry = (rm >> (32 - amount)) & 1; second = rm << amount; }
                            else { shiftCarry = amount == 32 ? rm & 1 : 0; second = 0; }
                            break;
                        case 1:
                            if (amount < 32) { shiftCarry = (rm >> (amount - 1)) & 1; second = rm >> amount; }
                            else { shiftCarry = amount == 32 ? rm >> 31 : 0; second = 0; }
                            break;
                        case 2:
                            if (amount < 32) { shiftCarry = (rm >> (amount - 1)) & 1; second = (uint)((int)rm >> amount); }
                            else { shiftCarry = rm >> 31; second = (uint)((int)rm >> 31); }
                            break;
                        default:
                            amount &= 31;
                            if (amount == 0) { shiftCarry = rm >> 31; second = rm; }
                            else { shiftCarry = (rm >> (amount - 1)) & 1; second = BitOperations.RotateRight(rm, amount); }
                            break;
                    }
                }
            }
            uint result = ~second;
            if (i.Rd == PC)
            {
                r[PC].u32 = result & ~3u;
                cpu.runState->Branched = 1;
                // S with R15: restore CPSR from the mode's SPSR.
                if ((raw & 0x00100000u) != 0 && cpu.SPSR != null) cpu.SetStatus(*cpu.SPSR);
                return 0;
            }
            r[i.Rd].u32 = result;
            if ((raw & 0x00100000u) != 0)
            {
                cpsr = (cpsr & ~(N | Z | C)) | (result & N) | (result == 0 ? Z : 0u) | (shiftCarry << 29);
                *cpu.CPSR = cpsr;
            }
            return 0;
        }

        private static int _ASM_TST(ARM7 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint raw = i.Raw32;
            uint cpsr = *cpu.CPSR;
            uint shiftCarry = (cpsr >> 29) & 1;
            uint second;
            if ((raw & 0x02000000u) != 0)
            {
                int rotation = (int)((raw >> 8) & 15) * 2;
                second = BitOperations.RotateRight(raw & 0xFF, rotation);
                if (rotation != 0) shiftCarry = second >> 31;
            }
            else if ((raw & 0x10u) == 0)
            {
                uint rm = r[i.Rm].u32;
                int amount = i.Shift;
                switch ((raw >> 5) & 3)
                {
                    case 0:
                        if (amount == 0) second = rm;
                        else { shiftCarry = (rm >> (32 - amount)) & 1; second = rm << amount; }
                        break;
                    case 1:
                        if (amount == 0) { shiftCarry = rm >> 31; second = 0; }
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = rm >> amount; }
                        break;
                    case 2:
                        if (amount == 0) { shiftCarry = rm >> 31; second = (uint)((int)rm >> 31); }
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = (uint)((int)rm >> amount); }
                        break;
                    default:
                        if (amount == 0) { second = (((cpsr >> 29) & 1) << 31) | (rm >> 1); shiftCarry = rm & 1; } // RRX
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = BitOperations.RotateRight(rm, amount); }
                        break;
                }
            }
            else
            {
                // Register-specified shifts see R15 as the opcode address + 12.
                uint rm = i.Rm == PC ? r[PC].u32 + 4 : r[i.Rm].u32;
                int amount = (int)((i.Rs == PC ? r[PC].u32 + 4 : r[i.Rs].u32) & 0xFF);
                if (amount == 0) second = rm;
                else
                {
                    switch ((raw >> 5) & 3)
                    {
                        case 0:
                            if (amount < 32) { shiftCarry = (rm >> (32 - amount)) & 1; second = rm << amount; }
                            else { shiftCarry = amount == 32 ? rm & 1 : 0; second = 0; }
                            break;
                        case 1:
                            if (amount < 32) { shiftCarry = (rm >> (amount - 1)) & 1; second = rm >> amount; }
                            else { shiftCarry = amount == 32 ? rm >> 31 : 0; second = 0; }
                            break;
                        case 2:
                            if (amount < 32) { shiftCarry = (rm >> (amount - 1)) & 1; second = (uint)((int)rm >> amount); }
                            else { shiftCarry = rm >> 31; second = (uint)((int)rm >> 31); }
                            break;
                        default:
                            amount &= 31;
                            if (amount == 0) { shiftCarry = rm >> 31; second = rm; }
                            else { shiftCarry = (rm >> (amount - 1)) & 1; second = BitOperations.RotateRight(rm, amount); }
                            break;
                    }
                }
            }
            uint first = i.Rn == PC && (raw & 0x02000010u) == 0x10u ? r[PC].u32 + 4 : r[i.Rn].u32;
            uint result = first & second;
            cpsr = (cpsr & ~(N | Z | C)) | (result & N) | (result == 0 ? Z : 0u) | (shiftCarry << 29);
            *cpu.CPSR = cpsr;
            return 0;
        }

        private static int _ASM_TEQ(ARM7 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint raw = i.Raw32;
            uint cpsr = *cpu.CPSR;
            uint shiftCarry = (cpsr >> 29) & 1;
            uint second;
            if ((raw & 0x02000000u) != 0)
            {
                int rotation = (int)((raw >> 8) & 15) * 2;
                second = BitOperations.RotateRight(raw & 0xFF, rotation);
                if (rotation != 0) shiftCarry = second >> 31;
            }
            else if ((raw & 0x10u) == 0)
            {
                uint rm = r[i.Rm].u32;
                int amount = i.Shift;
                switch ((raw >> 5) & 3)
                {
                    case 0:
                        if (amount == 0) second = rm;
                        else { shiftCarry = (rm >> (32 - amount)) & 1; second = rm << amount; }
                        break;
                    case 1:
                        if (amount == 0) { shiftCarry = rm >> 31; second = 0; }
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = rm >> amount; }
                        break;
                    case 2:
                        if (amount == 0) { shiftCarry = rm >> 31; second = (uint)((int)rm >> 31); }
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = (uint)((int)rm >> amount); }
                        break;
                    default:
                        if (amount == 0) { second = (((cpsr >> 29) & 1) << 31) | (rm >> 1); shiftCarry = rm & 1; } // RRX
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = BitOperations.RotateRight(rm, amount); }
                        break;
                }
            }
            else
            {
                // Register-specified shifts see R15 as the opcode address + 12.
                uint rm = i.Rm == PC ? r[PC].u32 + 4 : r[i.Rm].u32;
                int amount = (int)((i.Rs == PC ? r[PC].u32 + 4 : r[i.Rs].u32) & 0xFF);
                if (amount == 0) second = rm;
                else
                {
                    switch ((raw >> 5) & 3)
                    {
                        case 0:
                            if (amount < 32) { shiftCarry = (rm >> (32 - amount)) & 1; second = rm << amount; }
                            else { shiftCarry = amount == 32 ? rm & 1 : 0; second = 0; }
                            break;
                        case 1:
                            if (amount < 32) { shiftCarry = (rm >> (amount - 1)) & 1; second = rm >> amount; }
                            else { shiftCarry = amount == 32 ? rm >> 31 : 0; second = 0; }
                            break;
                        case 2:
                            if (amount < 32) { shiftCarry = (rm >> (amount - 1)) & 1; second = (uint)((int)rm >> amount); }
                            else { shiftCarry = rm >> 31; second = (uint)((int)rm >> 31); }
                            break;
                        default:
                            amount &= 31;
                            if (amount == 0) { shiftCarry = rm >> 31; second = rm; }
                            else { shiftCarry = (rm >> (amount - 1)) & 1; second = BitOperations.RotateRight(rm, amount); }
                            break;
                    }
                }
            }
            uint first = i.Rn == PC && (raw & 0x02000010u) == 0x10u ? r[PC].u32 + 4 : r[i.Rn].u32;
            uint result = first ^ second;
            cpsr = (cpsr & ~(N | Z | C)) | (result & N) | (result == 0 ? Z : 0u) | (shiftCarry << 29);
            *cpu.CPSR = cpsr;
            return 0;
        }

        private static int _ASM_ADD(ARM7 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint raw = i.Raw32;
            uint cpsr = *cpu.CPSR;
            uint shiftCarry = (cpsr >> 29) & 1;
            uint second;
            if ((raw & 0x02000000u) != 0)
            {
                int rotation = (int)((raw >> 8) & 15) * 2;
                second = BitOperations.RotateRight(raw & 0xFF, rotation);
                if (rotation != 0) shiftCarry = second >> 31;
            }
            else if ((raw & 0x10u) == 0)
            {
                uint rm = r[i.Rm].u32;
                int amount = i.Shift;
                switch ((raw >> 5) & 3)
                {
                    case 0:
                        if (amount == 0) second = rm;
                        else { shiftCarry = (rm >> (32 - amount)) & 1; second = rm << amount; }
                        break;
                    case 1:
                        if (amount == 0) { shiftCarry = rm >> 31; second = 0; }
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = rm >> amount; }
                        break;
                    case 2:
                        if (amount == 0) { shiftCarry = rm >> 31; second = (uint)((int)rm >> 31); }
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = (uint)((int)rm >> amount); }
                        break;
                    default:
                        if (amount == 0) { second = (((cpsr >> 29) & 1) << 31) | (rm >> 1); shiftCarry = rm & 1; } // RRX
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = BitOperations.RotateRight(rm, amount); }
                        break;
                }
            }
            else
            {
                // Register-specified shifts see R15 as the opcode address + 12.
                uint rm = i.Rm == PC ? r[PC].u32 + 4 : r[i.Rm].u32;
                int amount = (int)((i.Rs == PC ? r[PC].u32 + 4 : r[i.Rs].u32) & 0xFF);
                if (amount == 0) second = rm;
                else
                {
                    switch ((raw >> 5) & 3)
                    {
                        case 0:
                            if (amount < 32) { shiftCarry = (rm >> (32 - amount)) & 1; second = rm << amount; }
                            else { shiftCarry = amount == 32 ? rm & 1 : 0; second = 0; }
                            break;
                        case 1:
                            if (amount < 32) { shiftCarry = (rm >> (amount - 1)) & 1; second = rm >> amount; }
                            else { shiftCarry = amount == 32 ? rm >> 31 : 0; second = 0; }
                            break;
                        case 2:
                            if (amount < 32) { shiftCarry = (rm >> (amount - 1)) & 1; second = (uint)((int)rm >> amount); }
                            else { shiftCarry = rm >> 31; second = (uint)((int)rm >> 31); }
                            break;
                        default:
                            amount &= 31;
                            if (amount == 0) { shiftCarry = rm >> 31; second = rm; }
                            else { shiftCarry = (rm >> (amount - 1)) & 1; second = BitOperations.RotateRight(rm, amount); }
                            break;
                    }
                }
            }
            uint first = i.Rn == PC && (raw & 0x02000010u) == 0x10u ? r[PC].u32 + 4 : r[i.Rn].u32;
            ulong wide = (ulong)first + second;
            uint result = (uint)wide;
            uint carry = (uint)(wide >> 32);
            uint overflow = (~(first ^ second) & (first ^ result)) >> 31;
            if (i.Rd == PC)
            {
                r[PC].u32 = result & ~3u;
                cpu.runState->Branched = 1;
                // S with R15: restore CPSR from the mode's SPSR.
                if ((raw & 0x00100000u) != 0 && cpu.SPSR != null) cpu.SetStatus(*cpu.SPSR);
                return 0;
            }
            r[i.Rd].u32 = result;
            if ((raw & 0x00100000u) != 0)
            {
                cpsr = (cpsr & ~(N | Z | C | V)) | (result & N) | (result == 0 ? Z : 0u) | (carry << 29) | (overflow << 28);
                *cpu.CPSR = cpsr;
            }
            return 0;
        }

        private static int _ASM_ADC(ARM7 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint raw = i.Raw32;
            uint cpsr = *cpu.CPSR;
            uint shiftCarry = (cpsr >> 29) & 1;
            uint second;
            if ((raw & 0x02000000u) != 0)
            {
                int rotation = (int)((raw >> 8) & 15) * 2;
                second = BitOperations.RotateRight(raw & 0xFF, rotation);
                if (rotation != 0) shiftCarry = second >> 31;
            }
            else if ((raw & 0x10u) == 0)
            {
                uint rm = r[i.Rm].u32;
                int amount = i.Shift;
                switch ((raw >> 5) & 3)
                {
                    case 0:
                        if (amount == 0) second = rm;
                        else { shiftCarry = (rm >> (32 - amount)) & 1; second = rm << amount; }
                        break;
                    case 1:
                        if (amount == 0) { shiftCarry = rm >> 31; second = 0; }
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = rm >> amount; }
                        break;
                    case 2:
                        if (amount == 0) { shiftCarry = rm >> 31; second = (uint)((int)rm >> 31); }
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = (uint)((int)rm >> amount); }
                        break;
                    default:
                        if (amount == 0) { second = (((cpsr >> 29) & 1) << 31) | (rm >> 1); shiftCarry = rm & 1; } // RRX
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = BitOperations.RotateRight(rm, amount); }
                        break;
                }
            }
            else
            {
                // Register-specified shifts see R15 as the opcode address + 12.
                uint rm = i.Rm == PC ? r[PC].u32 + 4 : r[i.Rm].u32;
                int amount = (int)((i.Rs == PC ? r[PC].u32 + 4 : r[i.Rs].u32) & 0xFF);
                if (amount == 0) second = rm;
                else
                {
                    switch ((raw >> 5) & 3)
                    {
                        case 0:
                            if (amount < 32) { shiftCarry = (rm >> (32 - amount)) & 1; second = rm << amount; }
                            else { shiftCarry = amount == 32 ? rm & 1 : 0; second = 0; }
                            break;
                        case 1:
                            if (amount < 32) { shiftCarry = (rm >> (amount - 1)) & 1; second = rm >> amount; }
                            else { shiftCarry = amount == 32 ? rm >> 31 : 0; second = 0; }
                            break;
                        case 2:
                            if (amount < 32) { shiftCarry = (rm >> (amount - 1)) & 1; second = (uint)((int)rm >> amount); }
                            else { shiftCarry = rm >> 31; second = (uint)((int)rm >> 31); }
                            break;
                        default:
                            amount &= 31;
                            if (amount == 0) { shiftCarry = rm >> 31; second = rm; }
                            else { shiftCarry = (rm >> (amount - 1)) & 1; second = BitOperations.RotateRight(rm, amount); }
                            break;
                    }
                }
            }
            uint first = i.Rn == PC && (raw & 0x02000010u) == 0x10u ? r[PC].u32 + 4 : r[i.Rn].u32;
            ulong wide = (ulong)first + second + ((cpsr >> 29) & 1);
            uint result = (uint)wide;
            uint carry = (uint)(wide >> 32);
            uint overflow = (~(first ^ second) & (first ^ result)) >> 31;
            if (i.Rd == PC)
            {
                r[PC].u32 = result & ~3u;
                cpu.runState->Branched = 1;
                // S with R15: restore CPSR from the mode's SPSR.
                if ((raw & 0x00100000u) != 0 && cpu.SPSR != null) cpu.SetStatus(*cpu.SPSR);
                return 0;
            }
            r[i.Rd].u32 = result;
            if ((raw & 0x00100000u) != 0)
            {
                cpsr = (cpsr & ~(N | Z | C | V)) | (result & N) | (result == 0 ? Z : 0u) | (carry << 29) | (overflow << 28);
                *cpu.CPSR = cpsr;
            }
            return 0;
        }

        private static int _ASM_SUB(ARM7 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint raw = i.Raw32;
            uint cpsr = *cpu.CPSR;
            uint shiftCarry = (cpsr >> 29) & 1;
            uint second;
            if ((raw & 0x02000000u) != 0)
            {
                int rotation = (int)((raw >> 8) & 15) * 2;
                second = BitOperations.RotateRight(raw & 0xFF, rotation);
                if (rotation != 0) shiftCarry = second >> 31;
            }
            else if ((raw & 0x10u) == 0)
            {
                uint rm = r[i.Rm].u32;
                int amount = i.Shift;
                switch ((raw >> 5) & 3)
                {
                    case 0:
                        if (amount == 0) second = rm;
                        else { shiftCarry = (rm >> (32 - amount)) & 1; second = rm << amount; }
                        break;
                    case 1:
                        if (amount == 0) { shiftCarry = rm >> 31; second = 0; }
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = rm >> amount; }
                        break;
                    case 2:
                        if (amount == 0) { shiftCarry = rm >> 31; second = (uint)((int)rm >> 31); }
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = (uint)((int)rm >> amount); }
                        break;
                    default:
                        if (amount == 0) { second = (((cpsr >> 29) & 1) << 31) | (rm >> 1); shiftCarry = rm & 1; } // RRX
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = BitOperations.RotateRight(rm, amount); }
                        break;
                }
            }
            else
            {
                // Register-specified shifts see R15 as the opcode address + 12.
                uint rm = i.Rm == PC ? r[PC].u32 + 4 : r[i.Rm].u32;
                int amount = (int)((i.Rs == PC ? r[PC].u32 + 4 : r[i.Rs].u32) & 0xFF);
                if (amount == 0) second = rm;
                else
                {
                    switch ((raw >> 5) & 3)
                    {
                        case 0:
                            if (amount < 32) { shiftCarry = (rm >> (32 - amount)) & 1; second = rm << amount; }
                            else { shiftCarry = amount == 32 ? rm & 1 : 0; second = 0; }
                            break;
                        case 1:
                            if (amount < 32) { shiftCarry = (rm >> (amount - 1)) & 1; second = rm >> amount; }
                            else { shiftCarry = amount == 32 ? rm >> 31 : 0; second = 0; }
                            break;
                        case 2:
                            if (amount < 32) { shiftCarry = (rm >> (amount - 1)) & 1; second = (uint)((int)rm >> amount); }
                            else { shiftCarry = rm >> 31; second = (uint)((int)rm >> 31); }
                            break;
                        default:
                            amount &= 31;
                            if (amount == 0) { shiftCarry = rm >> 31; second = rm; }
                            else { shiftCarry = (rm >> (amount - 1)) & 1; second = BitOperations.RotateRight(rm, amount); }
                            break;
                    }
                }
            }
            uint first = i.Rn == PC && (raw & 0x02000010u) == 0x10u ? r[PC].u32 + 4 : r[i.Rn].u32;
            uint result = first - second;
            uint carry = first >= second ? 1u : 0u;
            uint overflow = ((first ^ second) & (first ^ result)) >> 31;
            if (i.Rd == PC)
            {
                r[PC].u32 = result & ~3u;
                cpu.runState->Branched = 1;
                // S with R15: restore CPSR from the mode's SPSR.
                if ((raw & 0x00100000u) != 0 && cpu.SPSR != null) cpu.SetStatus(*cpu.SPSR);
                return 0;
            }
            r[i.Rd].u32 = result;
            if ((raw & 0x00100000u) != 0)
            {
                cpsr = (cpsr & ~(N | Z | C | V)) | (result & N) | (result == 0 ? Z : 0u) | (carry << 29) | (overflow << 28);
                *cpu.CPSR = cpsr;
            }
            return 0;
        }

        private static int _ASM_RSB(ARM7 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint raw = i.Raw32;
            uint cpsr = *cpu.CPSR;
            uint shiftCarry = (cpsr >> 29) & 1;
            uint second;
            if ((raw & 0x02000000u) != 0)
            {
                int rotation = (int)((raw >> 8) & 15) * 2;
                second = BitOperations.RotateRight(raw & 0xFF, rotation);
                if (rotation != 0) shiftCarry = second >> 31;
            }
            else if ((raw & 0x10u) == 0)
            {
                uint rm = r[i.Rm].u32;
                int amount = i.Shift;
                switch ((raw >> 5) & 3)
                {
                    case 0:
                        if (amount == 0) second = rm;
                        else { shiftCarry = (rm >> (32 - amount)) & 1; second = rm << amount; }
                        break;
                    case 1:
                        if (amount == 0) { shiftCarry = rm >> 31; second = 0; }
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = rm >> amount; }
                        break;
                    case 2:
                        if (amount == 0) { shiftCarry = rm >> 31; second = (uint)((int)rm >> 31); }
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = (uint)((int)rm >> amount); }
                        break;
                    default:
                        if (amount == 0) { second = (((cpsr >> 29) & 1) << 31) | (rm >> 1); shiftCarry = rm & 1; } // RRX
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = BitOperations.RotateRight(rm, amount); }
                        break;
                }
            }
            else
            {
                // Register-specified shifts see R15 as the opcode address + 12.
                uint rm = i.Rm == PC ? r[PC].u32 + 4 : r[i.Rm].u32;
                int amount = (int)((i.Rs == PC ? r[PC].u32 + 4 : r[i.Rs].u32) & 0xFF);
                if (amount == 0) second = rm;
                else
                {
                    switch ((raw >> 5) & 3)
                    {
                        case 0:
                            if (amount < 32) { shiftCarry = (rm >> (32 - amount)) & 1; second = rm << amount; }
                            else { shiftCarry = amount == 32 ? rm & 1 : 0; second = 0; }
                            break;
                        case 1:
                            if (amount < 32) { shiftCarry = (rm >> (amount - 1)) & 1; second = rm >> amount; }
                            else { shiftCarry = amount == 32 ? rm >> 31 : 0; second = 0; }
                            break;
                        case 2:
                            if (amount < 32) { shiftCarry = (rm >> (amount - 1)) & 1; second = (uint)((int)rm >> amount); }
                            else { shiftCarry = rm >> 31; second = (uint)((int)rm >> 31); }
                            break;
                        default:
                            amount &= 31;
                            if (amount == 0) { shiftCarry = rm >> 31; second = rm; }
                            else { shiftCarry = (rm >> (amount - 1)) & 1; second = BitOperations.RotateRight(rm, amount); }
                            break;
                    }
                }
            }
            uint first = i.Rn == PC && (raw & 0x02000010u) == 0x10u ? r[PC].u32 + 4 : r[i.Rn].u32;
            uint result = second - first;
            uint carry = second >= first ? 1u : 0u;
            uint overflow = ((second ^ first) & (second ^ result)) >> 31;
            if (i.Rd == PC)
            {
                r[PC].u32 = result & ~3u;
                cpu.runState->Branched = 1;
                // S with R15: restore CPSR from the mode's SPSR.
                if ((raw & 0x00100000u) != 0 && cpu.SPSR != null) cpu.SetStatus(*cpu.SPSR);
                return 0;
            }
            r[i.Rd].u32 = result;
            if ((raw & 0x00100000u) != 0)
            {
                cpsr = (cpsr & ~(N | Z | C | V)) | (result & N) | (result == 0 ? Z : 0u) | (carry << 29) | (overflow << 28);
                *cpu.CPSR = cpsr;
            }
            return 0;
        }

        private static int _ASM_SBC(ARM7 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint raw = i.Raw32;
            uint cpsr = *cpu.CPSR;
            uint shiftCarry = (cpsr >> 29) & 1;
            uint second;
            if ((raw & 0x02000000u) != 0)
            {
                int rotation = (int)((raw >> 8) & 15) * 2;
                second = BitOperations.RotateRight(raw & 0xFF, rotation);
                if (rotation != 0) shiftCarry = second >> 31;
            }
            else if ((raw & 0x10u) == 0)
            {
                uint rm = r[i.Rm].u32;
                int amount = i.Shift;
                switch ((raw >> 5) & 3)
                {
                    case 0:
                        if (amount == 0) second = rm;
                        else { shiftCarry = (rm >> (32 - amount)) & 1; second = rm << amount; }
                        break;
                    case 1:
                        if (amount == 0) { shiftCarry = rm >> 31; second = 0; }
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = rm >> amount; }
                        break;
                    case 2:
                        if (amount == 0) { shiftCarry = rm >> 31; second = (uint)((int)rm >> 31); }
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = (uint)((int)rm >> amount); }
                        break;
                    default:
                        if (amount == 0) { second = (((cpsr >> 29) & 1) << 31) | (rm >> 1); shiftCarry = rm & 1; } // RRX
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = BitOperations.RotateRight(rm, amount); }
                        break;
                }
            }
            else
            {
                // Register-specified shifts see R15 as the opcode address + 12.
                uint rm = i.Rm == PC ? r[PC].u32 + 4 : r[i.Rm].u32;
                int amount = (int)((i.Rs == PC ? r[PC].u32 + 4 : r[i.Rs].u32) & 0xFF);
                if (amount == 0) second = rm;
                else
                {
                    switch ((raw >> 5) & 3)
                    {
                        case 0:
                            if (amount < 32) { shiftCarry = (rm >> (32 - amount)) & 1; second = rm << amount; }
                            else { shiftCarry = amount == 32 ? rm & 1 : 0; second = 0; }
                            break;
                        case 1:
                            if (amount < 32) { shiftCarry = (rm >> (amount - 1)) & 1; second = rm >> amount; }
                            else { shiftCarry = amount == 32 ? rm >> 31 : 0; second = 0; }
                            break;
                        case 2:
                            if (amount < 32) { shiftCarry = (rm >> (amount - 1)) & 1; second = (uint)((int)rm >> amount); }
                            else { shiftCarry = rm >> 31; second = (uint)((int)rm >> 31); }
                            break;
                        default:
                            amount &= 31;
                            if (amount == 0) { shiftCarry = rm >> 31; second = rm; }
                            else { shiftCarry = (rm >> (amount - 1)) & 1; second = BitOperations.RotateRight(rm, amount); }
                            break;
                    }
                }
            }
            uint first = i.Rn == PC && (raw & 0x02000010u) == 0x10u ? r[PC].u32 + 4 : r[i.Rn].u32;
            ulong wide = (ulong)first - second - (1 - ((cpsr >> 29) & 1));
            uint result = (uint)wide;
            uint carry = (wide >> 32) == 0 ? 1u : 0u;
            uint overflow = ((first ^ second) & (first ^ result)) >> 31;
            if (i.Rd == PC)
            {
                r[PC].u32 = result & ~3u;
                cpu.runState->Branched = 1;
                // S with R15: restore CPSR from the mode's SPSR.
                if ((raw & 0x00100000u) != 0 && cpu.SPSR != null) cpu.SetStatus(*cpu.SPSR);
                return 0;
            }
            r[i.Rd].u32 = result;
            if ((raw & 0x00100000u) != 0)
            {
                cpsr = (cpsr & ~(N | Z | C | V)) | (result & N) | (result == 0 ? Z : 0u) | (carry << 29) | (overflow << 28);
                *cpu.CPSR = cpsr;
            }
            return 0;
        }

        private static int _ASM_RSC(ARM7 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint raw = i.Raw32;
            uint cpsr = *cpu.CPSR;
            uint shiftCarry = (cpsr >> 29) & 1;
            uint second;
            if ((raw & 0x02000000u) != 0)
            {
                int rotation = (int)((raw >> 8) & 15) * 2;
                second = BitOperations.RotateRight(raw & 0xFF, rotation);
                if (rotation != 0) shiftCarry = second >> 31;
            }
            else if ((raw & 0x10u) == 0)
            {
                uint rm = r[i.Rm].u32;
                int amount = i.Shift;
                switch ((raw >> 5) & 3)
                {
                    case 0:
                        if (amount == 0) second = rm;
                        else { shiftCarry = (rm >> (32 - amount)) & 1; second = rm << amount; }
                        break;
                    case 1:
                        if (amount == 0) { shiftCarry = rm >> 31; second = 0; }
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = rm >> amount; }
                        break;
                    case 2:
                        if (amount == 0) { shiftCarry = rm >> 31; second = (uint)((int)rm >> 31); }
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = (uint)((int)rm >> amount); }
                        break;
                    default:
                        if (amount == 0) { second = (((cpsr >> 29) & 1) << 31) | (rm >> 1); shiftCarry = rm & 1; } // RRX
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = BitOperations.RotateRight(rm, amount); }
                        break;
                }
            }
            else
            {
                // Register-specified shifts see R15 as the opcode address + 12.
                uint rm = i.Rm == PC ? r[PC].u32 + 4 : r[i.Rm].u32;
                int amount = (int)((i.Rs == PC ? r[PC].u32 + 4 : r[i.Rs].u32) & 0xFF);
                if (amount == 0) second = rm;
                else
                {
                    switch ((raw >> 5) & 3)
                    {
                        case 0:
                            if (amount < 32) { shiftCarry = (rm >> (32 - amount)) & 1; second = rm << amount; }
                            else { shiftCarry = amount == 32 ? rm & 1 : 0; second = 0; }
                            break;
                        case 1:
                            if (amount < 32) { shiftCarry = (rm >> (amount - 1)) & 1; second = rm >> amount; }
                            else { shiftCarry = amount == 32 ? rm >> 31 : 0; second = 0; }
                            break;
                        case 2:
                            if (amount < 32) { shiftCarry = (rm >> (amount - 1)) & 1; second = (uint)((int)rm >> amount); }
                            else { shiftCarry = rm >> 31; second = (uint)((int)rm >> 31); }
                            break;
                        default:
                            amount &= 31;
                            if (amount == 0) { shiftCarry = rm >> 31; second = rm; }
                            else { shiftCarry = (rm >> (amount - 1)) & 1; second = BitOperations.RotateRight(rm, amount); }
                            break;
                    }
                }
            }
            uint first = i.Rn == PC && (raw & 0x02000010u) == 0x10u ? r[PC].u32 + 4 : r[i.Rn].u32;
            ulong wide = (ulong)second - first - (1 - ((cpsr >> 29) & 1));
            uint result = (uint)wide;
            uint carry = (wide >> 32) == 0 ? 1u : 0u;
            uint overflow = ((second ^ first) & (second ^ result)) >> 31;
            if (i.Rd == PC)
            {
                r[PC].u32 = result & ~3u;
                cpu.runState->Branched = 1;
                // S with R15: restore CPSR from the mode's SPSR.
                if ((raw & 0x00100000u) != 0 && cpu.SPSR != null) cpu.SetStatus(*cpu.SPSR);
                return 0;
            }
            r[i.Rd].u32 = result;
            if ((raw & 0x00100000u) != 0)
            {
                cpsr = (cpsr & ~(N | Z | C | V)) | (result & N) | (result == 0 ? Z : 0u) | (carry << 29) | (overflow << 28);
                *cpu.CPSR = cpsr;
            }
            return 0;
        }

        private static int _ASM_CMP(ARM7 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint raw = i.Raw32;
            uint cpsr = *cpu.CPSR;
            uint shiftCarry = (cpsr >> 29) & 1;
            uint second;
            if ((raw & 0x02000000u) != 0)
            {
                int rotation = (int)((raw >> 8) & 15) * 2;
                second = BitOperations.RotateRight(raw & 0xFF, rotation);
                if (rotation != 0) shiftCarry = second >> 31;
            }
            else if ((raw & 0x10u) == 0)
            {
                uint rm = r[i.Rm].u32;
                int amount = i.Shift;
                switch ((raw >> 5) & 3)
                {
                    case 0:
                        if (amount == 0) second = rm;
                        else { shiftCarry = (rm >> (32 - amount)) & 1; second = rm << amount; }
                        break;
                    case 1:
                        if (amount == 0) { shiftCarry = rm >> 31; second = 0; }
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = rm >> amount; }
                        break;
                    case 2:
                        if (amount == 0) { shiftCarry = rm >> 31; second = (uint)((int)rm >> 31); }
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = (uint)((int)rm >> amount); }
                        break;
                    default:
                        if (amount == 0) { second = (((cpsr >> 29) & 1) << 31) | (rm >> 1); shiftCarry = rm & 1; } // RRX
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = BitOperations.RotateRight(rm, amount); }
                        break;
                }
            }
            else
            {
                // Register-specified shifts see R15 as the opcode address + 12.
                uint rm = i.Rm == PC ? r[PC].u32 + 4 : r[i.Rm].u32;
                int amount = (int)((i.Rs == PC ? r[PC].u32 + 4 : r[i.Rs].u32) & 0xFF);
                if (amount == 0) second = rm;
                else
                {
                    switch ((raw >> 5) & 3)
                    {
                        case 0:
                            if (amount < 32) { shiftCarry = (rm >> (32 - amount)) & 1; second = rm << amount; }
                            else { shiftCarry = amount == 32 ? rm & 1 : 0; second = 0; }
                            break;
                        case 1:
                            if (amount < 32) { shiftCarry = (rm >> (amount - 1)) & 1; second = rm >> amount; }
                            else { shiftCarry = amount == 32 ? rm >> 31 : 0; second = 0; }
                            break;
                        case 2:
                            if (amount < 32) { shiftCarry = (rm >> (amount - 1)) & 1; second = (uint)((int)rm >> amount); }
                            else { shiftCarry = rm >> 31; second = (uint)((int)rm >> 31); }
                            break;
                        default:
                            amount &= 31;
                            if (amount == 0) { shiftCarry = rm >> 31; second = rm; }
                            else { shiftCarry = (rm >> (amount - 1)) & 1; second = BitOperations.RotateRight(rm, amount); }
                            break;
                    }
                }
            }
            uint first = i.Rn == PC && (raw & 0x02000010u) == 0x10u ? r[PC].u32 + 4 : r[i.Rn].u32;
            uint result = first - second;
            uint carry = first >= second ? 1u : 0u;
            uint overflow = ((first ^ second) & (first ^ result)) >> 31;
            cpsr = (cpsr & ~(N | Z | C | V)) | (result & N) | (result == 0 ? Z : 0u) | (carry << 29) | (overflow << 28);
            *cpu.CPSR = cpsr;
            return 0;
        }

        private static int _ASM_CMN(ARM7 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint raw = i.Raw32;
            uint cpsr = *cpu.CPSR;
            uint shiftCarry = (cpsr >> 29) & 1;
            uint second;
            if ((raw & 0x02000000u) != 0)
            {
                int rotation = (int)((raw >> 8) & 15) * 2;
                second = BitOperations.RotateRight(raw & 0xFF, rotation);
                if (rotation != 0) shiftCarry = second >> 31;
            }
            else if ((raw & 0x10u) == 0)
            {
                uint rm = r[i.Rm].u32;
                int amount = i.Shift;
                switch ((raw >> 5) & 3)
                {
                    case 0:
                        if (amount == 0) second = rm;
                        else { shiftCarry = (rm >> (32 - amount)) & 1; second = rm << amount; }
                        break;
                    case 1:
                        if (amount == 0) { shiftCarry = rm >> 31; second = 0; }
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = rm >> amount; }
                        break;
                    case 2:
                        if (amount == 0) { shiftCarry = rm >> 31; second = (uint)((int)rm >> 31); }
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = (uint)((int)rm >> amount); }
                        break;
                    default:
                        if (amount == 0) { second = (((cpsr >> 29) & 1) << 31) | (rm >> 1); shiftCarry = rm & 1; } // RRX
                        else { shiftCarry = (rm >> (amount - 1)) & 1; second = BitOperations.RotateRight(rm, amount); }
                        break;
                }
            }
            else
            {
                // Register-specified shifts see R15 as the opcode address + 12.
                uint rm = i.Rm == PC ? r[PC].u32 + 4 : r[i.Rm].u32;
                int amount = (int)((i.Rs == PC ? r[PC].u32 + 4 : r[i.Rs].u32) & 0xFF);
                if (amount == 0) second = rm;
                else
                {
                    switch ((raw >> 5) & 3)
                    {
                        case 0:
                            if (amount < 32) { shiftCarry = (rm >> (32 - amount)) & 1; second = rm << amount; }
                            else { shiftCarry = amount == 32 ? rm & 1 : 0; second = 0; }
                            break;
                        case 1:
                            if (amount < 32) { shiftCarry = (rm >> (amount - 1)) & 1; second = rm >> amount; }
                            else { shiftCarry = amount == 32 ? rm >> 31 : 0; second = 0; }
                            break;
                        case 2:
                            if (amount < 32) { shiftCarry = (rm >> (amount - 1)) & 1; second = (uint)((int)rm >> amount); }
                            else { shiftCarry = rm >> 31; second = (uint)((int)rm >> 31); }
                            break;
                        default:
                            amount &= 31;
                            if (amount == 0) { shiftCarry = rm >> 31; second = rm; }
                            else { shiftCarry = (rm >> (amount - 1)) & 1; second = BitOperations.RotateRight(rm, amount); }
                            break;
                    }
                }
            }
            uint first = i.Rn == PC && (raw & 0x02000010u) == 0x10u ? r[PC].u32 + 4 : r[i.Rn].u32;
            ulong wide = (ulong)first + second;
            uint result = (uint)wide;
            uint carry = (uint)(wide >> 32);
            uint overflow = (~(first ^ second) & (first ^ result)) >> 31;
            cpsr = (cpsr & ~(N | Z | C | V)) | (result & N) | (result == 0 ? Z : 0u) | (carry << 29) | (overflow << 28);
            *cpu.CPSR = cpsr;
            return 0;
        }

        private static int _ASM_MRS(ARM7 cpu, ref ISA.ICacheEntry i)
        {
            cpu.GPr[i.Rd].u32 = (i.Raw32 & 0x00400000u) != 0 && cpu.SPSR != null ? *cpu.SPSR : *cpu.CPSR;
            return 0;
        }

        private static int _ASM_MSR(ARM7 cpu, ref ISA.ICacheEntry i)
        {
            uint raw = i.Raw32;
            uint value = (raw & 0x02000000u) != 0
                ? BitOperations.RotateRight(raw & 0xFF, (int)((raw >> 8) & 15) * 2)
                : cpu.GPr[i.Rm].u32;
            uint mask = ((raw & 0x00080000u) != 0 ? 0xFF000000u : 0) | ((raw & 0x00010000u) != 0 ? 0x000000FFu : 0);
            if ((raw & 0x00400000u) != 0)
            {
                if (cpu.SPSR != null) *cpu.SPSR = (*cpu.SPSR & ~mask) | (value & mask);
                return 0;
            }
            // User mode can only change the condition flags.
            if ((*cpu.CPSR & 0x1F) == MODE_USR) mask &= 0xFF000000u;
            cpu.SetStatus((*cpu.CPSR & ~mask) | (value & mask));
            return 0;
        }

        private static int _ASM_MUL(ARM7 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint result = r[i.Rm].u32 * r[i.Rs].u32;
            r[i.Rn].u32 = result;
            if ((i.Raw32 & 0x00100000u) != 0)
                *cpu.CPSR = (*cpu.CPSR & ~(N | Z)) | (result & N) | (result == 0 ? Z : 0u);
            return 0;
        }

        private static int _ASM_MLA(ARM7 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint result = r[i.Rm].u32 * r[i.Rs].u32 + r[i.Rd].u32;
            r[i.Rn].u32 = result;
            if ((i.Raw32 & 0x00100000u) != 0)
                *cpu.CPSR = (*cpu.CPSR & ~(N | Z)) | (result & N) | (result == 0 ? Z : 0u);
            return 0;
        }

        private static int _ASM_UMULL(ARM7 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            // RdHi = bits 19-16 (Rn field), RdLo = bits 15-12 (Rd field).
            ulong result = (ulong)r[i.Rm].u32 * r[i.Rs].u32;
            r[i.Rd].u32 = (uint)result;
            r[i.Rn].u32 = (uint)(result >> 32);
            if ((i.Raw32 & 0x00100000u) != 0)
                *cpu.CPSR = (*cpu.CPSR & ~(N | Z)) | ((uint)(result >> 32) & N) | (result == 0 ? Z : 0u);
            return 0;
        }

        private static int _ASM_UMLAL(ARM7 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            // RdHi = bits 19-16 (Rn field), RdLo = bits 15-12 (Rd field).
            ulong result = (ulong)r[i.Rm].u32 * r[i.Rs].u32;
            result += ((ulong)r[i.Rn].u32 << 32) | r[i.Rd].u32;
            r[i.Rd].u32 = (uint)result;
            r[i.Rn].u32 = (uint)(result >> 32);
            if ((i.Raw32 & 0x00100000u) != 0)
                *cpu.CPSR = (*cpu.CPSR & ~(N | Z)) | ((uint)(result >> 32) & N) | (result == 0 ? Z : 0u);
            return 0;
        }

        private static int _ASM_SMULL(ARM7 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            // RdHi = bits 19-16 (Rn field), RdLo = bits 15-12 (Rd field).
            ulong result = (ulong)((long)(int)r[i.Rm].u32 * (int)r[i.Rs].u32);
            r[i.Rd].u32 = (uint)result;
            r[i.Rn].u32 = (uint)(result >> 32);
            if ((i.Raw32 & 0x00100000u) != 0)
                *cpu.CPSR = (*cpu.CPSR & ~(N | Z)) | ((uint)(result >> 32) & N) | (result == 0 ? Z : 0u);
            return 0;
        }

        private static int _ASM_SMLAL(ARM7 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            // RdHi = bits 19-16 (Rn field), RdLo = bits 15-12 (Rd field).
            ulong result = (ulong)((long)(int)r[i.Rm].u32 * (int)r[i.Rs].u32);
            result += ((ulong)r[i.Rn].u32 << 32) | r[i.Rd].u32;
            r[i.Rd].u32 = (uint)result;
            r[i.Rn].u32 = (uint)(result >> 32);
            if ((i.Raw32 & 0x00100000u) != 0)
                *cpu.CPSR = (*cpu.CPSR & ~(N | Z)) | ((uint)(result >> 32) & N) | (result == 0 ? Z : 0u);
            return 0;
        }

        private static int _ASM_LDR(ARM7 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint raw = i.Raw32;
            uint offset;
            if ((raw & 0x02000000u) == 0)
                offset = i.Immediate;
            else
            {
                if ((raw & 0x10u) != 0)
                {
                    cpu.FaultContext = $"ARM7 register-shifted transfer offset {raw:X8} is undefined.";
                    return HardwareUnavailable;
                }
                uint rm = r[i.Rm].u32;
                int amount = i.Shift;
                switch ((raw >> 5) & 3)
                {
                    case 0: offset = rm << amount; break;
                    case 1: offset = amount == 0 ? 0 : rm >> amount; break;
                    case 2: offset = (uint)((int)rm >> (amount == 0 ? 31 : amount)); break;
                    default: offset = amount == 0 ? (((*cpu.CPSR >> 29) & 1) << 31) | (rm >> 1) : BitOperations.RotateRight(rm, amount); break;
                }
            }
            bool pre = (raw & 0x01000000u) != 0;
            bool writeBack = !pre || (raw & 0x00200000u) != 0;
            uint baseAddress = r[i.Rn].u32;
            uint target = (raw & 0x00800000u) != 0 ? baseAddress + offset : baseAddress - offset;
            uint address = pre ? target : baseAddress;
            int result = cpu.tlb.TLB_Read(address & ~3u, 32, out r[DATA].u32);
            if (result < 0) return result;
            // Unaligned word loads rotate the addressed byte into the low lane.
            uint value = BitOperations.RotateRight(r[DATA].u32, (int)(address & 3) * 8);
            if (writeBack && i.Rn != PC) r[i.Rn].u32 = target;
            if (i.Rd == PC)
            {
                r[PC].u32 = value & ~3u;
                cpu.runState->Branched = 1;
            }
            else
                r[i.Rd].u32 = value;
            return 0;
        }

        private static int _ASM_LDRB(ARM7 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint raw = i.Raw32;
            uint offset;
            if ((raw & 0x02000000u) == 0)
                offset = i.Immediate;
            else
            {
                if ((raw & 0x10u) != 0)
                {
                    cpu.FaultContext = $"ARM7 register-shifted transfer offset {raw:X8} is undefined.";
                    return HardwareUnavailable;
                }
                uint rm = r[i.Rm].u32;
                int amount = i.Shift;
                switch ((raw >> 5) & 3)
                {
                    case 0: offset = rm << amount; break;
                    case 1: offset = amount == 0 ? 0 : rm >> amount; break;
                    case 2: offset = (uint)((int)rm >> (amount == 0 ? 31 : amount)); break;
                    default: offset = amount == 0 ? (((*cpu.CPSR >> 29) & 1) << 31) | (rm >> 1) : BitOperations.RotateRight(rm, amount); break;
                }
            }
            bool pre = (raw & 0x01000000u) != 0;
            bool writeBack = !pre || (raw & 0x00200000u) != 0;
            uint baseAddress = r[i.Rn].u32;
            uint target = (raw & 0x00800000u) != 0 ? baseAddress + offset : baseAddress - offset;
            uint address = pre ? target : baseAddress;
            int result = cpu.tlb.TLB_Read(address, 8, out r[DATA].u32);
            if (result < 0) return result;
            uint value = r[DATA].u32;
            if (writeBack && i.Rn != PC) r[i.Rn].u32 = target;
            if (i.Rd == PC)
            {
                r[PC].u32 = value & ~3u;
                cpu.runState->Branched = 1;
            }
            else
                r[i.Rd].u32 = value;
            return 0;
        }

        private static int _ASM_STR(ARM7 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint raw = i.Raw32;
            uint offset;
            if ((raw & 0x02000000u) == 0)
                offset = i.Immediate;
            else
            {
                if ((raw & 0x10u) != 0)
                {
                    cpu.FaultContext = $"ARM7 register-shifted transfer offset {raw:X8} is undefined.";
                    return HardwareUnavailable;
                }
                uint rm = r[i.Rm].u32;
                int amount = i.Shift;
                switch ((raw >> 5) & 3)
                {
                    case 0: offset = rm << amount; break;
                    case 1: offset = amount == 0 ? 0 : rm >> amount; break;
                    case 2: offset = (uint)((int)rm >> (amount == 0 ? 31 : amount)); break;
                    default: offset = amount == 0 ? (((*cpu.CPSR >> 29) & 1) << 31) | (rm >> 1) : BitOperations.RotateRight(rm, amount); break;
                }
            }
            bool pre = (raw & 0x01000000u) != 0;
            bool writeBack = !pre || (raw & 0x00200000u) != 0;
            uint baseAddress = r[i.Rn].u32;
            uint target = (raw & 0x00800000u) != 0 ? baseAddress + offset : baseAddress - offset;
            uint address = pre ? target : baseAddress;
            // A stored R15 is the opcode address + 12.
            r[DATA].u32 = i.Rd == PC ? r[PC].u32 + 4 : r[i.Rd].u32;
            int result = cpu.tlb.TLB_Write(address & ~3u, 32, r[DATA].u32);
            if (result < 0) return result;
            if (writeBack && i.Rn != PC) r[i.Rn].u32 = target;
            return 0;
        }

        private static int _ASM_STRB(ARM7 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint raw = i.Raw32;
            uint offset;
            if ((raw & 0x02000000u) == 0)
                offset = i.Immediate;
            else
            {
                if ((raw & 0x10u) != 0)
                {
                    cpu.FaultContext = $"ARM7 register-shifted transfer offset {raw:X8} is undefined.";
                    return HardwareUnavailable;
                }
                uint rm = r[i.Rm].u32;
                int amount = i.Shift;
                switch ((raw >> 5) & 3)
                {
                    case 0: offset = rm << amount; break;
                    case 1: offset = amount == 0 ? 0 : rm >> amount; break;
                    case 2: offset = (uint)((int)rm >> (amount == 0 ? 31 : amount)); break;
                    default: offset = amount == 0 ? (((*cpu.CPSR >> 29) & 1) << 31) | (rm >> 1) : BitOperations.RotateRight(rm, amount); break;
                }
            }
            bool pre = (raw & 0x01000000u) != 0;
            bool writeBack = !pre || (raw & 0x00200000u) != 0;
            uint baseAddress = r[i.Rn].u32;
            uint target = (raw & 0x00800000u) != 0 ? baseAddress + offset : baseAddress - offset;
            uint address = pre ? target : baseAddress;
            // A stored R15 is the opcode address + 12.
            r[DATA].u32 = i.Rd == PC ? r[PC].u32 + 4 : r[i.Rd].u32;
            int result = cpu.tlb.TLB_Write(address, 8, r[DATA].u32);
            if (result < 0) return result;
            if (writeBack && i.Rn != PC) r[i.Rn].u32 = target;
            return 0;
        }

        private static int _ASM_LDM(ARM7 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint raw = i.Raw32;
            uint list = i.RegList;
            if (list == 0)
            {
                cpu.FaultContext = $"ARM7 block transfer with an empty register list ({raw:X8}).";
                return HardwareUnavailable;
            }
            bool pre = (raw & 0x01000000u) != 0, up = (raw & 0x00800000u) != 0;
            bool psr = (raw & 0x00400000u) != 0, writeBack = (raw & 0x00200000u) != 0;
            uint count = (uint)BitOperations.PopCount(list);
            uint baseAddress = r[i.Rn].u32;
            uint address = (up ? baseAddress + (pre ? 4u : 0u) : baseAddress - count * 4 + (pre ? 0u : 4u)) & ~3u;
            uint final = up ? baseAddress + count * 4 : baseAddress - count * 4;
            uint mode = *cpu.CPSR & 0x1F;
            bool fiq = mode == MODE_FIQ;
            bool banked = mode == MODE_FIQ || mode == MODE_SVC || mode == MODE_ABT || mode == MODE_IRQ || mode == MODE_UND;
            // S without R15 in the list transfers the User bank.
            bool userBank = psr && (list & 0x8000u) == 0;
            if (writeBack) r[i.Rn].u32 = final;
            for (int k = 0; k < 16; k++)
            {
                if ((list & (1u << k)) == 0) continue;
                int result = cpu.tlb.TLB_Read(address, 32, out r[DATA].u32);
                if (result < 0) return result;
                address += 4;
                uint value = r[DATA].u32;
                if (k == PC)
                {
                    r[PC].u32 = value & ~3u;
                    cpu.runState->Branched = 1;
                    if (psr && cpu.SPSR != null) cpu.SetStatus(*cpu.SPSR);
                }
                else if (userBank && fiq && k >= 8 && k <= 12) r[USR_HIGH + k - 8].u32 = value;
                else if (userBank && banked && k >= 13) r[BANK_USR + k - 13].u32 = value;
                else r[k].u32 = value;
            }
            return 0;
        }

        private static int _ASM_STM(ARM7 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint raw = i.Raw32;
            uint list = i.RegList;
            if (list == 0)
            {
                cpu.FaultContext = $"ARM7 block transfer with an empty register list ({raw:X8}).";
                return HardwareUnavailable;
            }
            bool pre = (raw & 0x01000000u) != 0, up = (raw & 0x00800000u) != 0;
            bool psr = (raw & 0x00400000u) != 0, writeBack = (raw & 0x00200000u) != 0;
            uint count = (uint)BitOperations.PopCount(list);
            uint baseAddress = r[i.Rn].u32;
            uint address = (up ? baseAddress + (pre ? 4u : 0u) : baseAddress - count * 4 + (pre ? 0u : 4u)) & ~3u;
            uint final = up ? baseAddress + count * 4 : baseAddress - count * 4;
            uint mode = *cpu.CPSR & 0x1F;
            bool fiq = mode == MODE_FIQ;
            bool banked = mode == MODE_FIQ || mode == MODE_SVC || mode == MODE_ABT || mode == MODE_IRQ || mode == MODE_UND;
            bool first = true;
            for (int k = 0; k < 16; k++)
            {
                if ((list & (1u << k)) == 0) continue;
                uint value;
                if (k == PC) value = r[PC].u32 + 4;
                else if (psr && fiq && k >= 8 && k <= 12) value = r[USR_HIGH + k - 8].u32;
                else if (psr && banked && k >= 13) value = r[BANK_USR + k - 13].u32;
                else value = r[k].u32;
                // The base is stored as written back unless it is the first register.
                if (k == i.Rn && writeBack && !first) value = final;
                r[DATA].u32 = value;
                int result = cpu.tlb.TLB_Write(address, 32, r[DATA].u32);
                if (result < 0) return result;
                address += 4;
                first = false;
            }
            if (writeBack) r[i.Rn].u32 = final;
            return 0;
        }

        private static int _ASM_SWP(ARM7 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint address = r[i.Rn].u32;
            r[TMP].u32 = r[i.Rm].u32;
            int result = cpu.tlb.TLB_Read(address & ~3u, 32, out r[DATA].u32);
            if (result < 0) return result;
            result = cpu.tlb.TLB_Write(address & ~3u, 32, r[TMP].u32);
            if (result < 0) return result;
            r[i.Rd].u32 = BitOperations.RotateRight(r[DATA].u32, (int)(address & 3) * 8);
            return 0;
        }

        private static int _ASM_SWPB(ARM7 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint address = r[i.Rn].u32;
            r[TMP].u32 = r[i.Rm].u32;
            int result = cpu.tlb.TLB_Read(address, 8, out r[DATA].u32);
            if (result < 0) return result;
            result = cpu.tlb.TLB_Write(address, 8, r[TMP].u32);
            if (result < 0) return result;
            r[i.Rd].u32 = r[DATA].u32;
            return 0;
        }

        private static int _ASM_B(ARM7 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            r[PC].u32 = (r[PC].u32 + (uint)((int)(i.AddressOffset << 8) >> 6)) & ~3u;
            cpu.runState->Branched = 1;
            return 0;
        }

        private static int _ASM_BL(ARM7 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            uint pc = r[PC].u32;
            r[LR].u32 = pc - 4;
            r[PC].u32 = (pc + (uint)((int)(i.AddressOffset << 8) >> 6)) & ~3u;
            cpu.runState->Branched = 1;
            return 0;
        }

        private static int _ASM_SWI(ARM7 cpu, ref ISA.ICacheEntry i)
        {
            Register* r = cpu.GPr;
            // Supervisor call: bank to SVC, save CPSR, mask IRQ, vector 0x08.
            uint previous = *cpu.CPSR;
            cpu.SetStatus((previous & ~0x1Fu) | MODE_SVC | I);
            *cpu.SPSR = previous;
            r[LR].u32 = r[PC].u32 - 4;
            r[PC].u32 = 0x08;
            cpu.runState->Branched = 1;
            return 0;
        }

        // No coprocessors are attached to the AICA ARM7.
        private static int UndefinedCoprocessor(ARM7 cpu, ref ISA.ICacheEntry i)
        {
            cpu.FaultContext = $"ARM7 coprocessor instruction {i.Raw32:X8} (no coprocessor is attached).";
            return HardwareUnavailable;
        }
    }
}
