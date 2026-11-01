using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator
{
    public sealed unsafe partial class CPU
    {
        private static int _ASM_MFC0(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0 && (status & 0x18) != 0 && (status & 0x10000000) == 0)
                return CoprocessorUnusable;

            cpu.GPr[instruction.Rt].u64 = unchecked((ulong)(long)(int)cpu.CPr[instruction.Rd]);
            return 0;
        }

        private static int _ASM_MTC0(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0 && (status & 0x18) != 0 && (status & 0x10000000) == 0)
                return CoprocessorUnusable;

            int register = instruction.Rd;
            ulong value = unchecked((ulong)(long)cpu.GPr[instruction.Rt].s32);
            ulong mask = CP0WriteMasks[register];
            cpu.CPr[register] = (cpu.CPr[register] & ~mask) | (value & mask);

            if (register == Compare)
                cpu.CPr[Cause] &= ~0x8000UL;
            else if (register == Wired)
                cpu.CPr[Random] = 31;
            if (register == EntryHi)
                cpu.tlb.Invalidate();
            else if (register == Status)
            {
                ulong current = cpu.CPr[Status];
                *cpu.tlb.Mode = (current & 6) != 0 ? TLB.Kernel :
                    (current & 0x18) == 0x10 ? TLB.User :
                    (current & 0x18) == 0x08 ? TLB.Supervisor : TLB.Kernel;
                cpu.tlb.Generation++;
            }
            return 0;
        }

        private static int _ASM_DMFC0(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0 && (status & 0x18) != 0 && (status & 0x10000000) == 0)
                return CoprocessorUnusable;

            cpu.GPr[instruction.Rt].u64 = cpu.CPr[instruction.Rd];
            return 0;
        }

        private static int _ASM_DMTC0(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0 && (status & 0x18) != 0 && (status & 0x10000000) == 0)
                return CoprocessorUnusable;

            int register = instruction.Rd;
            ulong value = cpu.GPr[instruction.Rt].u64;
            ulong mask = CP0WriteMasks[register];
            cpu.CPr[register] = (cpu.CPr[register] & ~mask) | (value & mask);

            if (register == Compare)
                cpu.CPr[Cause] &= ~0x8000UL;
            else if (register == Wired)
                cpu.CPr[Random] = 31;
            if (register == EntryHi)
                cpu.tlb.Invalidate();
            else if (register == Status)
            {
                ulong current = cpu.CPr[Status];
                *cpu.tlb.Mode = (current & 6) != 0 ? TLB.Kernel :
                    (current & 0x18) == 0x10 ? TLB.User :
                    (current & 0x18) == 0x08 ? TLB.Supervisor : TLB.Kernel;
                cpu.tlb.Generation++;
            }
            return 0;
        }

        private static int _ASM_ERET(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0 && (status & 0x18) != 0 && (status & 0x10000000) == 0)
                return CoprocessorUnusable;

            if ((status & 4) != 0)
            {
                cpu.runState->GlobalIndex = cpu.CPr[ErrorEPC] >> 2;
                cpu.CPr[Status] &= ~4UL;
            }
            else
            {
                cpu.runState->GlobalIndex = cpu.CPr[EPC] >> 2;
                cpu.CPr[Status] &= ~2UL;
            }
            cpu.runState->Redirect = 1;
            cpu.runState->BranchPending = 0;
            cpu.runState->Linked = 0;
            ulong current = cpu.CPr[Status];
            *cpu.tlb.Mode = (current & 6) != 0 ? TLB.Kernel :
                (current & 0x18) == 0x10 ? TLB.User :
                (current & 0x18) == 0x08 ? TLB.Supervisor : TLB.Kernel;
            cpu.tlb.Generation++;
            return 0;
        }

        private static int _ASM_TLBP(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0 && (status & 0x18) != 0 && (status & 0x10000000) == 0)
                return CoprocessorUnusable;

            cpu.CPr[Index] = 0x80000000;
            ulong requested = cpu.CPr[EntryHi];
            for (int i = 0; i < cpu.tlb.Entries.Length; i++)
            {
                ref Memory.TLB.Entry entry = ref cpu.tlb.Entries[i];
                if (entry.Defined == 0) continue;
                ulong mask = (ulong)entry.PageMask | 0x1fff;
                if ((entry.EntryHi & ~(mask | 0xffUL)) != (requested & ~(mask | 0xffUL)))
                    continue;
                bool global = (entry.EntryLo0 & entry.EntryLo1 & 1) != 0;
                if (!global && (entry.EntryHi & 0xff) != (requested & 0xff))
                    continue;

                cpu.CPr[Index] = (uint)i;
                break;
            }
            return 0;
        }

        private static int _ASM_TLBR(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0 && (status & 0x18) != 0 && (status & 0x10000000) == 0)
                return CoprocessorUnusable;

            ref Memory.TLB.Entry entry = ref cpu.tlb.Entries[cpu.CPr[Index] & 31];
            cpu.CPr[PageMask] = entry.PageMask;
            cpu.CPr[EntryHi] = entry.EntryHi & ~(ulong)entry.PageMask;
            cpu.CPr[EntryLo0] = entry.EntryLo0;
            cpu.CPr[EntryLo1] = entry.EntryLo1;
            cpu.tlb.Invalidate();
            return 0;
        }

        private static int _ASM_TLBWI(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0 && (status & 0x18) != 0 && (status & 0x10000000) == 0)
                return CoprocessorUnusable;

            ref Memory.TLB.Entry entry = ref cpu.tlb.Entries[cpu.CPr[Index] & 31];
            entry.PageMask = (uint)cpu.CPr[PageMask] & 0x01ffe000;
            entry.EntryHi = cpu.CPr[EntryHi] & 0xc00000ffffffe0ff & ~(ulong)entry.PageMask;
            entry.EntryLo0 = (uint)cpu.CPr[EntryLo0] & 0x03ffffff;
            entry.EntryLo1 = (uint)cpu.CPr[EntryLo1] & 0x03ffffff;
            entry.Defined = 1;
            cpu.tlb.Invalidate();
            return 0;
        }

        private static int _ASM_TLBWR(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0 && (status & 0x18) != 0 && (status & 0x10000000) == 0)
                return CoprocessorUnusable;

            ref Memory.TLB.Entry entry = ref cpu.tlb.Entries[cpu.CPr[Random] & 31];
            entry.PageMask = (uint)cpu.CPr[PageMask] & 0x01ffe000;
            entry.EntryHi = cpu.CPr[EntryHi] & 0xc00000ffffffe0ff & ~(ulong)entry.PageMask;
            entry.EntryLo0 = (uint)cpu.CPr[EntryLo0] & 0x03ffffff;
            entry.EntryLo1 = (uint)cpu.CPr[EntryLo1] & 0x03ffffff;
            entry.Defined = 1;
            cpu.tlb.Invalidate();
            return 0;
        }

        private static int _ASM_LL(CPU cpu, ref VR4300.ICacheEntry instruction)
        {

            ulong address = unchecked(cpu.GPr[instruction.Rs].u64 + (ulong)(long)instruction.Imm);
            int result = cpu.bus.Read_CPU(cpu, address, DATA, 32, linked: true);
            if (result != 0)
                return result;

            cpu.GPr[instruction.Rt].u64 = unchecked((ulong)(long)cpu.GPr[DATA].s32);
            return 0;
        }

        private static int _ASM_SC(CPU cpu, ref VR4300.ICacheEntry instruction)
        {

            ulong address = unchecked(cpu.GPr[instruction.Rs].u64 + (ulong)(long)instruction.Imm);
            return cpu.bus.Write_CPU(cpu, address, instruction.Rt, 32, conditional: true);
        }

        private static int _ASM_LLD(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0)
            {
                bool user32 = (status & 0x18) == 0x10 && (status & 0x20) == 0;
                bool supervisor32 = (status & 0x18) == 0x08 && (status & 0x40) == 0;
                if (user32 || supervisor32)
                    return InstructionModeViolation;
            }

            ulong address = unchecked(cpu.GPr[instruction.Rs].u64 + (ulong)(long)instruction.Imm);
            int result = cpu.bus.Read_CPU(cpu, address, DATA, 64, linked: true);
            if (result != 0)
                return result;

            cpu.GPr[instruction.Rt].u64 = cpu.GPr[DATA].u64;
            return 0;
        }

        private static int _ASM_SCD(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0)
            {
                bool user32 = (status & 0x18) == 0x10 && (status & 0x20) == 0;
                bool supervisor32 = (status & 0x18) == 0x08 && (status & 0x40) == 0;
                if (user32 || supervisor32)
                    return InstructionModeViolation;
            }

            ulong address = unchecked(cpu.GPr[instruction.Rs].u64 + (ulong)(long)instruction.Imm);
            return cpu.bus.Write_CPU(cpu, address, instruction.Rt, 64, conditional: true);
        }

        private static int _ASM_ADD(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            long value = (long)cpu.GPr[instruction.Rs].s32 + cpu.GPr[instruction.Rt].s32;
            if (value < int.MinValue || value > int.MaxValue)
                return Overflow;

            cpu.GPr[instruction.Rd].u64 = unchecked((ulong)(long)value);
            return 0;
        }

        private static int _ASM_ADDI(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            long value = (long)cpu.GPr[instruction.Rs].s32 + instruction.Imm;
            if (value < int.MinValue || value > int.MaxValue)
                return Overflow;

            cpu.GPr[instruction.Rt].u64 = unchecked((ulong)(long)value);
            return 0;
        }

        private static int _ASM_ADDIU(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.GPr[instruction.Rt].u64 = unchecked((ulong)(long)(int)(cpu.GPr[instruction.Rs].u32 + (uint)instruction.Imm));
            return 0;
        }

        private static int _ASM_ADDU(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.GPr[instruction.Rd].u64 = unchecked((ulong)(long)(int)(cpu.GPr[instruction.Rs].u32 + cpu.GPr[instruction.Rt].u32));
            return 0;
        }

        private static int _ASM_AND(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.GPr[instruction.Rd].u64 = cpu.GPr[instruction.Rs].u64 & cpu.GPr[instruction.Rt].u64;
            return 0;
        }

        private static int _ASM_ANDI(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.GPr[instruction.Rt].u64 = cpu.GPr[instruction.Rs].u64 & instruction.uImm;
            return 0;
        }

        private static int _ASM_BEQ(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.runState->BranchPending = 1;
            if (cpu.GPr[instruction.Rs].u64 == cpu.GPr[instruction.Rt].u64)
            {
                cpu.runState->BranchIndex = unchecked(cpu.runState->GlobalIndex + 1 + (ulong)(long)instruction.Imm);
                if (cpu.runState->BranchIndex == cpu.runState->GlobalIndex &&
                    ((cpu.CPr[Status] & 7) != 1 || (cpu.CPr[Status] & 0xff00) == 0))
                {
                    cpu.LastError = $"N64 VR4300 critical system halt: self-branch at PC=0x{cpu.runState->GlobalIndex << 2:X16}, instruction=0x{instruction.Raw32:X8}, Status=0x{cpu.CPr[Status]:X8}, Cause=0x{cpu.CPr[Cause]:X8}, MI=0x{cpu.bus.mi.Pending:X8}, mask=0x{cpu.bus.mi.Mask:X8}.";
                    return CriticalError;
                }
            }
            return 0;
        }

        private static int _ASM_BEQL(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.runState->BranchPending = 1;
            if (cpu.GPr[instruction.Rs].u64 == cpu.GPr[instruction.Rt].u64)
            {
                cpu.runState->BranchIndex = unchecked(cpu.runState->GlobalIndex + 1 + (ulong)(long)instruction.Imm);
                if (cpu.runState->BranchIndex == cpu.runState->GlobalIndex &&
                    ((cpu.CPr[Status] & 7) != 1 || (cpu.CPr[Status] & 0xff00) == 0))
                {
                    cpu.LastError = $"N64 VR4300 critical system halt: self-branch at PC=0x{cpu.runState->GlobalIndex << 2:X16}, instruction=0x{instruction.Raw32:X8}, Status=0x{cpu.CPr[Status]:X8}, Cause=0x{cpu.CPr[Cause]:X8}, MI=0x{cpu.bus.mi.Pending:X8}, mask=0x{cpu.bus.mi.Mask:X8}.";
                    return CriticalError;
                }
            }
            else
            {
                cpu.runState->SkipDelay = 1;
                cpu.runState->BranchPending = 0;
            }
            return 0;
        }

        private static int _ASM_BGEZ(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.runState->BranchPending = 1;
            if (cpu.GPr[instruction.Rs].s64 >= 0)
            {
                cpu.runState->BranchIndex = unchecked(cpu.runState->GlobalIndex + 1 + (ulong)(long)instruction.Imm);
                if (cpu.runState->BranchIndex == cpu.runState->GlobalIndex &&
                    ((cpu.CPr[Status] & 7) != 1 || (cpu.CPr[Status] & 0xff00) == 0))
                {
                    cpu.LastError = $"N64 VR4300 critical system halt: self-branch at PC=0x{cpu.runState->GlobalIndex << 2:X16}, instruction=0x{instruction.Raw32:X8}, Status=0x{cpu.CPr[Status]:X8}, Cause=0x{cpu.CPr[Cause]:X8}, MI=0x{cpu.bus.mi.Pending:X8}, mask=0x{cpu.bus.mi.Mask:X8}.";
                    return CriticalError;
                }
            }
            return 0;
        }

        private static int _ASM_BGEZAL(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            bool taken = cpu.GPr[instruction.Rs].s64 >= 0;
            cpu.GPr[31].u64 = unchecked((cpu.runState->GlobalIndex << 2) + 8);
            cpu.runState->BranchPending = 1;
            if (taken)
            {
                cpu.runState->BranchIndex = unchecked(cpu.runState->GlobalIndex + 1 + (ulong)(long)instruction.Imm);
                if (cpu.runState->BranchIndex == cpu.runState->GlobalIndex &&
                    ((cpu.CPr[Status] & 7) != 1 || (cpu.CPr[Status] & 0xff00) == 0))
                {
                    cpu.LastError = $"N64 VR4300 critical system halt: self-branch at PC=0x{cpu.runState->GlobalIndex << 2:X16}, instruction=0x{instruction.Raw32:X8}, Status=0x{cpu.CPr[Status]:X8}, Cause=0x{cpu.CPr[Cause]:X8}, MI=0x{cpu.bus.mi.Pending:X8}, mask=0x{cpu.bus.mi.Mask:X8}.";
                    return CriticalError;
                }
            }
            return 0;
        }

        private static int _ASM_BGEZALL(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            bool taken = cpu.GPr[instruction.Rs].s64 >= 0;
            cpu.GPr[31].u64 = unchecked((cpu.runState->GlobalIndex << 2) + 8);
            cpu.runState->BranchPending = 1;
            if (taken)
            {
                cpu.runState->BranchIndex = unchecked(cpu.runState->GlobalIndex + 1 + (ulong)(long)instruction.Imm);
                if (cpu.runState->BranchIndex == cpu.runState->GlobalIndex &&
                    ((cpu.CPr[Status] & 7) != 1 || (cpu.CPr[Status] & 0xff00) == 0))
                {
                    cpu.LastError = $"N64 VR4300 critical system halt: self-branch at PC=0x{cpu.runState->GlobalIndex << 2:X16}, instruction=0x{instruction.Raw32:X8}, Status=0x{cpu.CPr[Status]:X8}, Cause=0x{cpu.CPr[Cause]:X8}, MI=0x{cpu.bus.mi.Pending:X8}, mask=0x{cpu.bus.mi.Mask:X8}.";
                    return CriticalError;
                }
            }
            else
            {
                cpu.runState->SkipDelay = 1;
                cpu.runState->BranchPending = 0;
            }
            return 0;
        }

        private static int _ASM_BGEZL(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.runState->BranchPending = 1;
            if (cpu.GPr[instruction.Rs].s64 >= 0)
            {
                cpu.runState->BranchIndex = unchecked(cpu.runState->GlobalIndex + 1 + (ulong)(long)instruction.Imm);
                if (cpu.runState->BranchIndex == cpu.runState->GlobalIndex &&
                    ((cpu.CPr[Status] & 7) != 1 || (cpu.CPr[Status] & 0xff00) == 0))
                {
                    cpu.LastError = $"N64 VR4300 critical system halt: self-branch at PC=0x{cpu.runState->GlobalIndex << 2:X16}, instruction=0x{instruction.Raw32:X8}, Status=0x{cpu.CPr[Status]:X8}, Cause=0x{cpu.CPr[Cause]:X8}, MI=0x{cpu.bus.mi.Pending:X8}, mask=0x{cpu.bus.mi.Mask:X8}.";
                    return CriticalError;
                }
            }
            else
            {
                cpu.runState->SkipDelay = 1;
                cpu.runState->BranchPending = 0;
            }
            return 0;
        }

        private static int _ASM_BGTZ(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.runState->BranchPending = 1;
            if (cpu.GPr[instruction.Rs].s64 > 0)
            {
                cpu.runState->BranchIndex = unchecked(cpu.runState->GlobalIndex + 1 + (ulong)(long)instruction.Imm);
                if (cpu.runState->BranchIndex == cpu.runState->GlobalIndex &&
                    ((cpu.CPr[Status] & 7) != 1 || (cpu.CPr[Status] & 0xff00) == 0))
                {
                    cpu.LastError = $"N64 VR4300 critical system halt: self-branch at PC=0x{cpu.runState->GlobalIndex << 2:X16}, instruction=0x{instruction.Raw32:X8}, Status=0x{cpu.CPr[Status]:X8}, Cause=0x{cpu.CPr[Cause]:X8}, MI=0x{cpu.bus.mi.Pending:X8}, mask=0x{cpu.bus.mi.Mask:X8}.";
                    return CriticalError;
                }
            }
            return 0;
        }

        private static int _ASM_BGTZL(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.runState->BranchPending = 1;
            if (cpu.GPr[instruction.Rs].s64 > 0)
            {
                cpu.runState->BranchIndex = unchecked(cpu.runState->GlobalIndex + 1 + (ulong)(long)instruction.Imm);
                if (cpu.runState->BranchIndex == cpu.runState->GlobalIndex &&
                    ((cpu.CPr[Status] & 7) != 1 || (cpu.CPr[Status] & 0xff00) == 0))
                {
                    cpu.LastError = $"N64 VR4300 critical system halt: self-branch at PC=0x{cpu.runState->GlobalIndex << 2:X16}, instruction=0x{instruction.Raw32:X8}, Status=0x{cpu.CPr[Status]:X8}, Cause=0x{cpu.CPr[Cause]:X8}, MI=0x{cpu.bus.mi.Pending:X8}, mask=0x{cpu.bus.mi.Mask:X8}.";
                    return CriticalError;
                }
            }
            else
            {
                cpu.runState->SkipDelay = 1;
                cpu.runState->BranchPending = 0;
            }
            return 0;
        }

        private static int _ASM_BLEZ(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.runState->BranchPending = 1;
            if (cpu.GPr[instruction.Rs].s64 <= 0)
            {
                cpu.runState->BranchIndex = unchecked(cpu.runState->GlobalIndex + 1 + (ulong)(long)instruction.Imm);
                if (cpu.runState->BranchIndex == cpu.runState->GlobalIndex &&
                    ((cpu.CPr[Status] & 7) != 1 || (cpu.CPr[Status] & 0xff00) == 0))
                {
                    cpu.LastError = $"N64 VR4300 critical system halt: self-branch at PC=0x{cpu.runState->GlobalIndex << 2:X16}, instruction=0x{instruction.Raw32:X8}, Status=0x{cpu.CPr[Status]:X8}, Cause=0x{cpu.CPr[Cause]:X8}, MI=0x{cpu.bus.mi.Pending:X8}, mask=0x{cpu.bus.mi.Mask:X8}.";
                    return CriticalError;
                }
            }
            return 0;
        }

        private static int _ASM_BLEZL(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.runState->BranchPending = 1;
            if (cpu.GPr[instruction.Rs].s64 <= 0)
            {
                cpu.runState->BranchIndex = unchecked(cpu.runState->GlobalIndex + 1 + (ulong)(long)instruction.Imm);
                if (cpu.runState->BranchIndex == cpu.runState->GlobalIndex &&
                    ((cpu.CPr[Status] & 7) != 1 || (cpu.CPr[Status] & 0xff00) == 0))
                {
                    cpu.LastError = $"N64 VR4300 critical system halt: self-branch at PC=0x{cpu.runState->GlobalIndex << 2:X16}, instruction=0x{instruction.Raw32:X8}, Status=0x{cpu.CPr[Status]:X8}, Cause=0x{cpu.CPr[Cause]:X8}, MI=0x{cpu.bus.mi.Pending:X8}, mask=0x{cpu.bus.mi.Mask:X8}.";
                    return CriticalError;
                }
            }
            else
            {
                cpu.runState->SkipDelay = 1;
                cpu.runState->BranchPending = 0;
            }
            return 0;
        }

        private static int _ASM_BLTZ(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.runState->BranchPending = 1;
            if (cpu.GPr[instruction.Rs].s64 < 0)
            {
                cpu.runState->BranchIndex = unchecked(cpu.runState->GlobalIndex + 1 + (ulong)(long)instruction.Imm);
                if (cpu.runState->BranchIndex == cpu.runState->GlobalIndex &&
                    ((cpu.CPr[Status] & 7) != 1 || (cpu.CPr[Status] & 0xff00) == 0))
                {
                    cpu.LastError = $"N64 VR4300 critical system halt: self-branch at PC=0x{cpu.runState->GlobalIndex << 2:X16}, instruction=0x{instruction.Raw32:X8}, Status=0x{cpu.CPr[Status]:X8}, Cause=0x{cpu.CPr[Cause]:X8}, MI=0x{cpu.bus.mi.Pending:X8}, mask=0x{cpu.bus.mi.Mask:X8}.";
                    return CriticalError;
                }
            }
            return 0;
        }

        private static int _ASM_BLTZAL(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            bool taken = cpu.GPr[instruction.Rs].s64 < 0;
            cpu.GPr[31].u64 = unchecked((cpu.runState->GlobalIndex << 2) + 8);
            cpu.runState->BranchPending = 1;
            if (taken)
            {
                cpu.runState->BranchIndex = unchecked(cpu.runState->GlobalIndex + 1 + (ulong)(long)instruction.Imm);
                if (cpu.runState->BranchIndex == cpu.runState->GlobalIndex &&
                    ((cpu.CPr[Status] & 7) != 1 || (cpu.CPr[Status] & 0xff00) == 0))
                {
                    cpu.LastError = $"N64 VR4300 critical system halt: self-branch at PC=0x{cpu.runState->GlobalIndex << 2:X16}, instruction=0x{instruction.Raw32:X8}, Status=0x{cpu.CPr[Status]:X8}, Cause=0x{cpu.CPr[Cause]:X8}, MI=0x{cpu.bus.mi.Pending:X8}, mask=0x{cpu.bus.mi.Mask:X8}.";
                    return CriticalError;
                }
            }
            return 0;
        }

        private static int _ASM_BLTZALL(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            bool taken = cpu.GPr[instruction.Rs].s64 < 0;
            cpu.GPr[31].u64 = unchecked((cpu.runState->GlobalIndex << 2) + 8);
            cpu.runState->BranchPending = 1;
            if (taken)
            {
                cpu.runState->BranchIndex = unchecked(cpu.runState->GlobalIndex + 1 + (ulong)(long)instruction.Imm);
                if (cpu.runState->BranchIndex == cpu.runState->GlobalIndex &&
                    ((cpu.CPr[Status] & 7) != 1 || (cpu.CPr[Status] & 0xff00) == 0))
                {
                    cpu.LastError = $"N64 VR4300 critical system halt: self-branch at PC=0x{cpu.runState->GlobalIndex << 2:X16}, instruction=0x{instruction.Raw32:X8}, Status=0x{cpu.CPr[Status]:X8}, Cause=0x{cpu.CPr[Cause]:X8}, MI=0x{cpu.bus.mi.Pending:X8}, mask=0x{cpu.bus.mi.Mask:X8}.";
                    return CriticalError;
                }
            }
            else
            {
                cpu.runState->SkipDelay = 1;
                cpu.runState->BranchPending = 0;
            }
            return 0;
        }

        private static int _ASM_BLTZL(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.runState->BranchPending = 1;
            if (cpu.GPr[instruction.Rs].s64 < 0)
            {
                cpu.runState->BranchIndex = unchecked(cpu.runState->GlobalIndex + 1 + (ulong)(long)instruction.Imm);
                if (cpu.runState->BranchIndex == cpu.runState->GlobalIndex &&
                    ((cpu.CPr[Status] & 7) != 1 || (cpu.CPr[Status] & 0xff00) == 0))
                {
                    cpu.LastError = $"N64 VR4300 critical system halt: self-branch at PC=0x{cpu.runState->GlobalIndex << 2:X16}, instruction=0x{instruction.Raw32:X8}, Status=0x{cpu.CPr[Status]:X8}, Cause=0x{cpu.CPr[Cause]:X8}, MI=0x{cpu.bus.mi.Pending:X8}, mask=0x{cpu.bus.mi.Mask:X8}.";
                    return CriticalError;
                }
            }
            else
            {
                cpu.runState->SkipDelay = 1;
                cpu.runState->BranchPending = 0;
            }
            return 0;
        }

        private static int _ASM_BNE(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.runState->BranchPending = 1;
            if (cpu.GPr[instruction.Rs].u64 != cpu.GPr[instruction.Rt].u64)
            {
                cpu.runState->BranchIndex = unchecked(cpu.runState->GlobalIndex + 1 + (ulong)(long)instruction.Imm);
                if (cpu.runState->BranchIndex == cpu.runState->GlobalIndex &&
                    ((cpu.CPr[Status] & 7) != 1 || (cpu.CPr[Status] & 0xff00) == 0))
                {
                    cpu.LastError = $"N64 VR4300 critical system halt: self-branch at PC=0x{cpu.runState->GlobalIndex << 2:X16}, instruction=0x{instruction.Raw32:X8}, Status=0x{cpu.CPr[Status]:X8}, Cause=0x{cpu.CPr[Cause]:X8}, MI=0x{cpu.bus.mi.Pending:X8}, mask=0x{cpu.bus.mi.Mask:X8}.";
                    return CriticalError;
                }
            }
            return 0;
        }

        private static int _ASM_BNEL(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.runState->BranchPending = 1;
            if (cpu.GPr[instruction.Rs].u64 != cpu.GPr[instruction.Rt].u64)
            {
                cpu.runState->BranchIndex = unchecked(cpu.runState->GlobalIndex + 1 + (ulong)(long)instruction.Imm);
                if (cpu.runState->BranchIndex == cpu.runState->GlobalIndex &&
                    ((cpu.CPr[Status] & 7) != 1 || (cpu.CPr[Status] & 0xff00) == 0))
                {
                    cpu.LastError = $"N64 VR4300 critical system halt: self-branch at PC=0x{cpu.runState->GlobalIndex << 2:X16}, instruction=0x{instruction.Raw32:X8}, Status=0x{cpu.CPr[Status]:X8}, Cause=0x{cpu.CPr[Cause]:X8}, MI=0x{cpu.bus.mi.Pending:X8}, mask=0x{cpu.bus.mi.Mask:X8}.";
                    return CriticalError;
                }
            }
            else
            {
                cpu.runState->SkipDelay = 1;
                cpu.runState->BranchPending = 0;
            }
            return 0;
        }

        private static int _ASM_BREAK(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            return Breakpoint;
        }

        private static int _ASM_DADD(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0)
            {
                bool user32 = (status & 0x18) == 0x10 && (status & 0x20) == 0;
                bool supervisor32 = (status & 0x18) == 0x08 && (status & 0x40) == 0;
                if (user32 || supervisor32)
                    return InstructionModeViolation;
            }

            Int128 value = (Int128)cpu.GPr[instruction.Rs].s64 + cpu.GPr[instruction.Rt].s64;
            if (value < long.MinValue || value > long.MaxValue)
                return Overflow;

            cpu.GPr[instruction.Rd].u64 = unchecked((ulong)(long)value);
            return 0;
        }

        private static int _ASM_DADDI(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0)
            {
                bool user32 = (status & 0x18) == 0x10 && (status & 0x20) == 0;
                bool supervisor32 = (status & 0x18) == 0x08 && (status & 0x40) == 0;
                if (user32 || supervisor32)
                    return InstructionModeViolation;
            }

            Int128 value = (Int128)cpu.GPr[instruction.Rs].s64 + instruction.Imm;
            if (value < long.MinValue || value > long.MaxValue)
                return Overflow;

            cpu.GPr[instruction.Rt].u64 = unchecked((ulong)(long)value);
            return 0;
        }

        private static int _ASM_DADDIU(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0)
            {
                bool user32 = (status & 0x18) == 0x10 && (status & 0x20) == 0;
                bool supervisor32 = (status & 0x18) == 0x08 && (status & 0x40) == 0;
                if (user32 || supervisor32)
                    return InstructionModeViolation;
            }

            cpu.GPr[instruction.Rt].u64 = unchecked(cpu.GPr[instruction.Rs].u64 + (ulong)(long)instruction.Imm);
            return 0;
        }

        private static int _ASM_DADDU(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0)
            {
                bool user32 = (status & 0x18) == 0x10 && (status & 0x20) == 0;
                bool supervisor32 = (status & 0x18) == 0x08 && (status & 0x40) == 0;
                if (user32 || supervisor32)
                    return InstructionModeViolation;
            }

            cpu.GPr[instruction.Rd].u64 = unchecked(cpu.GPr[instruction.Rs].u64 + cpu.GPr[instruction.Rt].u64);
            return 0;
        }

        private static int _ASM_DDIV(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0)
            {
                bool user32 = (status & 0x18) == 0x10 && (status & 0x20) == 0;
                bool supervisor32 = (status & 0x18) == 0x08 && (status & 0x40) == 0;
                if (user32 || supervisor32)
                    return InstructionModeViolation;
            }

            long dividend = cpu.GPr[instruction.Rs].s64;
            long divisor = cpu.GPr[instruction.Rt].s64;
            if (divisor == 0)
            {
                cpu.HIlo[0].u64 = unchecked((ulong)dividend);
                cpu.HIlo[1].u64 = dividend < 0 ? 1UL : ulong.MaxValue;
                return 0;
            }

            if (dividend == long.MinValue && divisor == -1)
            {
                cpu.HIlo[0].u64 = 0;
                cpu.HIlo[1].u64 = unchecked((ulong)long.MinValue);
                return 0;
            }

            cpu.HIlo[0].u64 = unchecked((ulong)(dividend % divisor));
            cpu.HIlo[1].u64 = unchecked((ulong)(dividend / divisor));
            return 0;
        }

        private static int _ASM_DDIVU(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0)
            {
                bool user32 = (status & 0x18) == 0x10 && (status & 0x20) == 0;
                bool supervisor32 = (status & 0x18) == 0x08 && (status & 0x40) == 0;
                if (user32 || supervisor32)
                    return InstructionModeViolation;
            }

            ulong dividend = cpu.GPr[instruction.Rs].u64;
            ulong divisor = cpu.GPr[instruction.Rt].u64;
            if (divisor == 0)
            {
                cpu.HIlo[0].u64 = unchecked((ulong)dividend);
                cpu.HIlo[1].u64 = ulong.MaxValue;
                return 0;
            }

            cpu.HIlo[0].u64 = unchecked((ulong)(dividend % divisor));
            cpu.HIlo[1].u64 = unchecked((ulong)(dividend / divisor));
            return 0;
        }

        private static int _ASM_DIV(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            int dividend = cpu.GPr[instruction.Rs].s32;
            int divisor = cpu.GPr[instruction.Rt].s32;
            if (divisor == 0)
            {
                cpu.HIlo[0].u64 = unchecked((ulong)(long)(int)(dividend));
                cpu.HIlo[1].u64 = dividend < 0 ? 1UL : ulong.MaxValue;
                return 0;
            }

            if (dividend == int.MinValue && divisor == -1)
            {
                cpu.HIlo[0].u64 = 0;
                cpu.HIlo[1].u64 = unchecked((ulong)(long)int.MinValue);
                return 0;
            }

            cpu.HIlo[0].u64 = unchecked((ulong)(long)(int)(dividend % divisor));
            cpu.HIlo[1].u64 = unchecked((ulong)(long)(int)(dividend / divisor));
            return 0;
        }

        private static int _ASM_DIVU(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            uint dividend = cpu.GPr[instruction.Rs].u32;
            uint divisor = cpu.GPr[instruction.Rt].u32;
            if (divisor == 0)
            {
                cpu.HIlo[0].u64 = unchecked((ulong)(long)(int)(dividend));
                cpu.HIlo[1].u64 = ulong.MaxValue;
                return 0;
            }

            cpu.HIlo[0].u64 = unchecked((ulong)(long)(int)(dividend % divisor));
            cpu.HIlo[1].u64 = unchecked((ulong)(long)(int)(dividend / divisor));
            return 0;
        }

        private static int _ASM_DMULT(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0)
            {
                bool user32 = (status & 0x18) == 0x10 && (status & 0x20) == 0;
                bool supervisor32 = (status & 0x18) == 0x08 && (status & 0x40) == 0;
                if (user32 || supervisor32)
                    return InstructionModeViolation;
            }

            Int128 product = (Int128)cpu.GPr[instruction.Rs].s64 * cpu.GPr[instruction.Rt].s64;
            cpu.HIlo[0].u64 = unchecked((ulong)(product >> 64));
            cpu.HIlo[1].u64 = unchecked((ulong)product);
            return 0;
        }

        private static int _ASM_DMULTU(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0)
            {
                bool user32 = (status & 0x18) == 0x10 && (status & 0x20) == 0;
                bool supervisor32 = (status & 0x18) == 0x08 && (status & 0x40) == 0;
                if (user32 || supervisor32)
                    return InstructionModeViolation;
            }

            UInt128 product = (UInt128)cpu.GPr[instruction.Rs].u64 * cpu.GPr[instruction.Rt].u64;
            cpu.HIlo[0].u64 = unchecked((ulong)(product >> 64));
            cpu.HIlo[1].u64 = unchecked((ulong)product);
            return 0;
        }

        private static int _ASM_DSLL(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0)
            {
                bool user32 = (status & 0x18) == 0x10 && (status & 0x20) == 0;
                bool supervisor32 = (status & 0x18) == 0x08 && (status & 0x40) == 0;
                if (user32 || supervisor32)
                    return InstructionModeViolation;
            }

            cpu.GPr[instruction.Rd].u64 = unchecked((ulong)(cpu.GPr[instruction.Rt].u64 << instruction.Sa));
            return 0;
        }

        private static int _ASM_DSLL32(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0)
            {
                bool user32 = (status & 0x18) == 0x10 && (status & 0x20) == 0;
                bool supervisor32 = (status & 0x18) == 0x08 && (status & 0x40) == 0;
                if (user32 || supervisor32)
                    return InstructionModeViolation;
            }

            cpu.GPr[instruction.Rd].u64 = unchecked((ulong)(cpu.GPr[instruction.Rt].u64 << (instruction.Sa + 32)));
            return 0;
        }

        private static int _ASM_DSLLV(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0)
            {
                bool user32 = (status & 0x18) == 0x10 && (status & 0x20) == 0;
                bool supervisor32 = (status & 0x18) == 0x08 && (status & 0x40) == 0;
                if (user32 || supervisor32)
                    return InstructionModeViolation;
            }

            cpu.GPr[instruction.Rd].u64 = unchecked((ulong)(cpu.GPr[instruction.Rt].u64 << (int)(cpu.GPr[instruction.Rs].u64 & 63)));
            return 0;
        }

        private static int _ASM_DSRA(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0)
            {
                bool user32 = (status & 0x18) == 0x10 && (status & 0x20) == 0;
                bool supervisor32 = (status & 0x18) == 0x08 && (status & 0x40) == 0;
                if (user32 || supervisor32)
                    return InstructionModeViolation;
            }

            cpu.GPr[instruction.Rd].u64 = unchecked((ulong)(cpu.GPr[instruction.Rt].s64 >> instruction.Sa));
            return 0;
        }

        private static int _ASM_DSRA32(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0)
            {
                bool user32 = (status & 0x18) == 0x10 && (status & 0x20) == 0;
                bool supervisor32 = (status & 0x18) == 0x08 && (status & 0x40) == 0;
                if (user32 || supervisor32)
                    return InstructionModeViolation;
            }

            cpu.GPr[instruction.Rd].u64 = unchecked((ulong)(cpu.GPr[instruction.Rt].s64 >> (instruction.Sa + 32)));
            return 0;
        }

        private static int _ASM_DSRAV(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0)
            {
                bool user32 = (status & 0x18) == 0x10 && (status & 0x20) == 0;
                bool supervisor32 = (status & 0x18) == 0x08 && (status & 0x40) == 0;
                if (user32 || supervisor32)
                    return InstructionModeViolation;
            }

            cpu.GPr[instruction.Rd].u64 = unchecked((ulong)(cpu.GPr[instruction.Rt].s64 >> (int)(cpu.GPr[instruction.Rs].u64 & 63)));
            return 0;
        }

        private static int _ASM_DSRL(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0)
            {
                bool user32 = (status & 0x18) == 0x10 && (status & 0x20) == 0;
                bool supervisor32 = (status & 0x18) == 0x08 && (status & 0x40) == 0;
                if (user32 || supervisor32)
                    return InstructionModeViolation;
            }

            cpu.GPr[instruction.Rd].u64 = unchecked((ulong)(cpu.GPr[instruction.Rt].u64 >> instruction.Sa));
            return 0;
        }

        private static int _ASM_DSRL32(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0)
            {
                bool user32 = (status & 0x18) == 0x10 && (status & 0x20) == 0;
                bool supervisor32 = (status & 0x18) == 0x08 && (status & 0x40) == 0;
                if (user32 || supervisor32)
                    return InstructionModeViolation;
            }

            cpu.GPr[instruction.Rd].u64 = unchecked((ulong)(cpu.GPr[instruction.Rt].u64 >> (instruction.Sa + 32)));
            return 0;
        }

        private static int _ASM_DSRLV(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0)
            {
                bool user32 = (status & 0x18) == 0x10 && (status & 0x20) == 0;
                bool supervisor32 = (status & 0x18) == 0x08 && (status & 0x40) == 0;
                if (user32 || supervisor32)
                    return InstructionModeViolation;
            }

            cpu.GPr[instruction.Rd].u64 = unchecked((ulong)(cpu.GPr[instruction.Rt].u64 >> (int)(cpu.GPr[instruction.Rs].u64 & 63)));
            return 0;
        }

        private static int _ASM_DSUB(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0)
            {
                bool user32 = (status & 0x18) == 0x10 && (status & 0x20) == 0;
                bool supervisor32 = (status & 0x18) == 0x08 && (status & 0x40) == 0;
                if (user32 || supervisor32)
                    return InstructionModeViolation;
            }

            Int128 value = (Int128)cpu.GPr[instruction.Rs].s64 - cpu.GPr[instruction.Rt].s64;
            if (value < long.MinValue || value > long.MaxValue)
                return Overflow;

            cpu.GPr[instruction.Rd].u64 = unchecked((ulong)(long)value);
            return 0;
        }

        private static int _ASM_DSUBU(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0)
            {
                bool user32 = (status & 0x18) == 0x10 && (status & 0x20) == 0;
                bool supervisor32 = (status & 0x18) == 0x08 && (status & 0x40) == 0;
                if (user32 || supervisor32)
                    return InstructionModeViolation;
            }

            cpu.GPr[instruction.Rd].u64 = unchecked(cpu.GPr[instruction.Rs].u64 - cpu.GPr[instruction.Rt].u64);
            return 0;
        }

        private static int _ASM_J(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong target = (((cpu.runState->GlobalIndex << 2) + 4) & ~0x0fffffffUL) | ((ulong)instruction.Target << 2);
            cpu.runState->BranchIndex = target >> 2;
            if (cpu.runState->BranchIndex == cpu.runState->GlobalIndex &&
                    ((cpu.CPr[Status] & 7) != 1 || (cpu.CPr[Status] & 0xff00) == 0))
            {
                cpu.LastError = $"N64 VR4300 critical system halt: self-branch at PC=0x{cpu.runState->GlobalIndex << 2:X16}, instruction=0x{instruction.Raw32:X8}, Status=0x{cpu.CPr[Status]:X8}, Cause=0x{cpu.CPr[Cause]:X8}, MI=0x{cpu.bus.mi.Pending:X8}, mask=0x{cpu.bus.mi.Mask:X8}.";
                return CriticalError;
            }
            cpu.runState->BranchPending = 1;
            return 0;
        }

        private static int _ASM_JAL(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong target = (((cpu.runState->GlobalIndex << 2) + 4) & ~0x0fffffffUL) | ((ulong)instruction.Target << 2);
            cpu.GPr[31].u64 = unchecked((cpu.runState->GlobalIndex << 2) + 8);
            cpu.runState->BranchIndex = target >> 2;
            if (cpu.runState->BranchIndex == cpu.runState->GlobalIndex &&
                    ((cpu.CPr[Status] & 7) != 1 || (cpu.CPr[Status] & 0xff00) == 0))
            {
                cpu.LastError = $"N64 VR4300 critical system halt: self-branch at PC=0x{cpu.runState->GlobalIndex << 2:X16}, instruction=0x{instruction.Raw32:X8}, Status=0x{cpu.CPr[Status]:X8}, Cause=0x{cpu.CPr[Cause]:X8}, MI=0x{cpu.bus.mi.Pending:X8}, mask=0x{cpu.bus.mi.Mask:X8}.";
                return CriticalError;
            }
            cpu.runState->BranchPending = 1;
            return 0;
        }

        private static int _ASM_JALR(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong target = cpu.GPr[instruction.Rs].u64;
            cpu.GPr[instruction.Rd].u64 = unchecked((cpu.runState->GlobalIndex << 2) + 8);
            cpu.runState->BranchIndex = target >> 2;
            if (cpu.runState->BranchIndex == cpu.runState->GlobalIndex &&
                    ((cpu.CPr[Status] & 7) != 1 || (cpu.CPr[Status] & 0xff00) == 0))
            {
                cpu.LastError = $"N64 VR4300 critical system halt: self-branch at PC=0x{cpu.runState->GlobalIndex << 2:X16}, instruction=0x{instruction.Raw32:X8}, Status=0x{cpu.CPr[Status]:X8}, Cause=0x{cpu.CPr[Cause]:X8}, MI=0x{cpu.bus.mi.Pending:X8}, mask=0x{cpu.bus.mi.Mask:X8}.";
                return CriticalError;
            }
            cpu.runState->BranchPending = 1;
            return 0;
        }

        private static int _ASM_JR(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong target = cpu.GPr[instruction.Rs].u64;
            cpu.runState->BranchIndex = target >> 2;
            if (cpu.runState->BranchIndex == cpu.runState->GlobalIndex &&
                    ((cpu.CPr[Status] & 7) != 1 || (cpu.CPr[Status] & 0xff00) == 0))
            {
                cpu.LastError = $"N64 VR4300 critical system halt: self-branch at PC=0x{cpu.runState->GlobalIndex << 2:X16}, instruction=0x{instruction.Raw32:X8}, Status=0x{cpu.CPr[Status]:X8}, Cause=0x{cpu.CPr[Cause]:X8}, MI=0x{cpu.bus.mi.Pending:X8}, mask=0x{cpu.bus.mi.Mask:X8}.";
                return CriticalError;
            }
            cpu.runState->BranchPending = 1;
            return 0;
        }

        private static int _ASM_LB(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong address = unchecked(cpu.GPr[instruction.Rs].u64 + (ulong)(long)instruction.Imm);
            int result = cpu.bus.Read_CPU(cpu, address, DATA, 8);
            if (result != 0)
                return result;

            cpu.GPr[instruction.Rt].u64 = unchecked((ulong)(long)(sbyte)cpu.GPr[DATA].u64);
            return 0;
        }

        private static int _ASM_LBU(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong address = unchecked(cpu.GPr[instruction.Rs].u64 + (ulong)(long)instruction.Imm);
            int result = cpu.bus.Read_CPU(cpu, address, DATA, 8);
            if (result != 0)
                return result;

            cpu.GPr[instruction.Rt].u64 = cpu.GPr[DATA].u64;
            return 0;
        }

        private static int _ASM_LD(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0)
            {
                bool user32 = (status & 0x18) == 0x10 && (status & 0x20) == 0;
                bool supervisor32 = (status & 0x18) == 0x08 && (status & 0x40) == 0;
                if (user32 || supervisor32)
                    return InstructionModeViolation;
            }

            ulong address = unchecked(cpu.GPr[instruction.Rs].u64 + (ulong)(long)instruction.Imm);
            int result = cpu.bus.Read_CPU(cpu, address, DATA, 64);
            if (result != 0)
                return result;

            cpu.GPr[instruction.Rt].u64 = cpu.GPr[DATA].u64;
            return 0;
        }

        private static int _ASM_LDL(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0)
            {
                bool user32 = (status & 0x18) == 0x10 && (status & 0x20) == 0;
                bool supervisor32 = (status & 0x18) == 0x08 && (status & 0x40) == 0;
                if (user32 || supervisor32)
                    return InstructionModeViolation;
            }

            ulong address = unchecked(cpu.GPr[instruction.Rs].u64 + (ulong)(long)instruction.Imm);
            int result = cpu.bus.Read_CPU(cpu, address & ~7UL, DATA, 64);
            if (result != 0)
            {
                if (result == AddressLoad)
                    cpu.CPr[BadVAddr] = address;
                return result;
            }

            int shift = (int)(address & 7) * 8;
            ulong preserved = shift == 0 ? 0 : cpu.GPr[instruction.Rt].u64 & (ulong.MaxValue >> (64 - shift));
            ulong value = (cpu.GPr[DATA].u64 << shift) | preserved;
            cpu.GPr[instruction.Rt].u64 = value;
            return 0;
        }

        private static int _ASM_LDR(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0)
            {
                bool user32 = (status & 0x18) == 0x10 && (status & 0x20) == 0;
                bool supervisor32 = (status & 0x18) == 0x08 && (status & 0x40) == 0;
                if (user32 || supervisor32)
                    return InstructionModeViolation;
            }

            ulong address = unchecked(cpu.GPr[instruction.Rs].u64 + (ulong)(long)instruction.Imm);
            int result = cpu.bus.Read_CPU(cpu, address & ~7UL, DATA, 64);
            if (result != 0)
            {
                if (result == AddressLoad)
                    cpu.CPr[BadVAddr] = address;
                return result;
            }

            int shift = (7 - (int)(address & 7)) * 8;
            ulong preserved = shift == 0 ? 0 : cpu.GPr[instruction.Rt].u64 & (ulong.MaxValue << (64 - shift));
            ulong value = (cpu.GPr[DATA].u64 >> shift) | preserved;
            cpu.GPr[instruction.Rt].u64 = value;
            return 0;
        }

        private static int _ASM_LH(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong address = unchecked(cpu.GPr[instruction.Rs].u64 + (ulong)(long)instruction.Imm);
            int result = cpu.bus.Read_CPU(cpu, address, DATA, 16);
            if (result != 0)
                return result;

            cpu.GPr[instruction.Rt].u64 = unchecked((ulong)(long)(short)cpu.GPr[DATA].u64);
            return 0;
        }

        private static int _ASM_LHU(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong address = unchecked(cpu.GPr[instruction.Rs].u64 + (ulong)(long)instruction.Imm);
            int result = cpu.bus.Read_CPU(cpu, address, DATA, 16);
            if (result != 0)
                return result;

            cpu.GPr[instruction.Rt].u64 = cpu.GPr[DATA].u64;
            return 0;
        }

        private static int _ASM_LUI(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.GPr[instruction.Rt].u64 = unchecked((ulong)(long)(int)(instruction.uImm << 16));
            return 0;
        }

        private static int _ASM_LW(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong address = unchecked(cpu.GPr[instruction.Rs].u64 + (ulong)(long)instruction.Imm);
            int result = cpu.bus.Read_CPU(cpu, address, DATA, 32);
            if (result != 0)
                return result;

            cpu.GPr[instruction.Rt].u64 = unchecked((ulong)(long)(int)cpu.GPr[DATA].u64);
            return 0;
        }

        private static int _ASM_LWL(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong address = unchecked(cpu.GPr[instruction.Rs].u64 + (ulong)(long)instruction.Imm);
            int result = cpu.bus.Read_CPU(cpu, address & ~3UL, DATA, 32);
            if (result != 0)
            {
                if (result == AddressLoad)
                    cpu.CPr[BadVAddr] = address;
                return result;
            }

            int shift = (int)(address & 3) * 8;
            uint preserved = shift == 0 ? 0 : cpu.GPr[instruction.Rt].u32 & (uint.MaxValue >> (32 - shift));
            uint value = (cpu.GPr[DATA].u32 << shift) | preserved;
            cpu.GPr[instruction.Rt].u64 = unchecked((ulong)(long)(int)(value));
            return 0;
        }

        private static int _ASM_LWR(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong address = unchecked(cpu.GPr[instruction.Rs].u64 + (ulong)(long)instruction.Imm);
            int result = cpu.bus.Read_CPU(cpu, address & ~3UL, DATA, 32);
            if (result != 0)
            {
                if (result == AddressLoad)
                    cpu.CPr[BadVAddr] = address;
                return result;
            }

            int shift = (3 - (int)(address & 3)) * 8;
            uint preserved = shift == 0 ? 0 : cpu.GPr[instruction.Rt].u32 & (uint.MaxValue << (32 - shift));
            uint value = (cpu.GPr[DATA].u32 >> shift) | preserved;
            cpu.GPr[instruction.Rt].u64 = unchecked((ulong)(long)(int)(value));
            return 0;
        }

        private static int _ASM_LWU(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0)
            {
                bool user32 = (status & 0x18) == 0x10 && (status & 0x20) == 0;
                bool supervisor32 = (status & 0x18) == 0x08 && (status & 0x40) == 0;
                if (user32 || supervisor32)
                    return InstructionModeViolation;
            }

            ulong address = unchecked(cpu.GPr[instruction.Rs].u64 + (ulong)(long)instruction.Imm);
            int result = cpu.bus.Read_CPU(cpu, address, DATA, 32);
            if (result != 0)
                return result;

            cpu.GPr[instruction.Rt].u64 = cpu.GPr[DATA].u64;
            return 0;
        }

        private static int _ASM_MFHI(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.GPr[instruction.Rd].u64 = cpu.HIlo[0].u64;
            return 0;
        }

        private static int _ASM_MFLO(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.GPr[instruction.Rd].u64 = cpu.HIlo[1].u64;
            return 0;
        }

        private static int _ASM_MTHI(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.HIlo[0].u64 = cpu.GPr[instruction.Rs].u64;
            return 0;
        }

        private static int _ASM_MTLO(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.HIlo[1].u64 = cpu.GPr[instruction.Rs].u64;
            return 0;
        }

        private static int _ASM_MULT(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            long product = (long)cpu.GPr[instruction.Rs].s32 * cpu.GPr[instruction.Rt].s32;
            cpu.HIlo[0].u64 = unchecked((ulong)(long)(int)(product >> 32));
            cpu.HIlo[1].u64 = unchecked((ulong)(long)(int)(product));
            return 0;
        }

        private static int _ASM_MULTU(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong product = (ulong)cpu.GPr[instruction.Rs].u32 * cpu.GPr[instruction.Rt].u32;
            cpu.HIlo[0].u64 = unchecked((ulong)(long)(int)(product >> 32));
            cpu.HIlo[1].u64 = unchecked((ulong)(long)(int)(product));
            return 0;
        }

        private static int _ASM_NOR(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.GPr[instruction.Rd].u64 = ~(cpu.GPr[instruction.Rs].u64 | cpu.GPr[instruction.Rt].u64);
            return 0;
        }

        private static int _ASM_OR(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.GPr[instruction.Rd].u64 = cpu.GPr[instruction.Rs].u64 | cpu.GPr[instruction.Rt].u64;
            return 0;
        }

        private static int _ASM_ORI(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.GPr[instruction.Rt].u64 = cpu.GPr[instruction.Rs].u64 | instruction.uImm;
            return 0;
        }

        private static int _ASM_SB(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong address = unchecked(cpu.GPr[instruction.Rs].u64 + (ulong)(long)instruction.Imm);
            return cpu.bus.Write_CPU(cpu, address, instruction.Rt, 8);
        }

        private static int _ASM_SD(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0)
            {
                bool user32 = (status & 0x18) == 0x10 && (status & 0x20) == 0;
                bool supervisor32 = (status & 0x18) == 0x08 && (status & 0x40) == 0;
                if (user32 || supervisor32)
                    return InstructionModeViolation;
            }

            ulong address = unchecked(cpu.GPr[instruction.Rs].u64 + (ulong)(long)instruction.Imm);
            return cpu.bus.Write_CPU(cpu, address, instruction.Rt, 64);
        }

        private static int _ASM_SDL(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0)
            {
                bool user32 = (status & 0x18) == 0x10 && (status & 0x20) == 0;
                bool supervisor32 = (status & 0x18) == 0x08 && (status & 0x40) == 0;
                if (user32 || supervisor32)
                    return InstructionModeViolation;
            }

            ulong address = unchecked(cpu.GPr[instruction.Rs].u64 + (ulong)(long)instruction.Imm);
            int result = cpu.bus.Read_CPU(cpu, address & ~7UL, DATA, 64);
            if (result != 0)
            {
                if (result == AddressLoad)
                    cpu.CPr[BadVAddr] = address;
                return result == AddressLoad ? AddressStore : result;
            }

            int shift = (int)(address & 7) * 8;
            ulong preserved = shift == 0 ? 0 : cpu.GPr[DATA].u64 & (ulong.MaxValue << (64 - shift));
            cpu.GPr[DATA].u64 = (cpu.GPr[instruction.Rt].u64 >> shift) | preserved;
            return cpu.bus.Write_CPU(cpu, address & ~7UL, DATA, 64);
        }

        private static int _ASM_SDR(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong status = cpu.CPr[Status];
            if ((status & 6) == 0)
            {
                bool user32 = (status & 0x18) == 0x10 && (status & 0x20) == 0;
                bool supervisor32 = (status & 0x18) == 0x08 && (status & 0x40) == 0;
                if (user32 || supervisor32)
                    return InstructionModeViolation;
            }

            ulong address = unchecked(cpu.GPr[instruction.Rs].u64 + (ulong)(long)instruction.Imm);
            int result = cpu.bus.Read_CPU(cpu, address & ~7UL, DATA, 64);
            if (result != 0)
            {
                if (result == AddressLoad)
                    cpu.CPr[BadVAddr] = address;
                return result == AddressLoad ? AddressStore : result;
            }

            int shift = (7 - (int)(address & 7)) * 8;
            ulong preserved = shift == 0 ? 0 : cpu.GPr[DATA].u64 & (ulong.MaxValue >> (64 - shift));
            cpu.GPr[DATA].u64 = (cpu.GPr[instruction.Rt].u64 << shift) | preserved;
            return cpu.bus.Write_CPU(cpu, address & ~7UL, DATA, 64);
        }

        private static int _ASM_SH(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong address = unchecked(cpu.GPr[instruction.Rs].u64 + (ulong)(long)instruction.Imm);
            return cpu.bus.Write_CPU(cpu, address, instruction.Rt, 16);
        }

        private static int _ASM_SLL(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.GPr[instruction.Rd].u64 = unchecked((ulong)(long)(int)(cpu.GPr[instruction.Rt].u32 << instruction.Sa));
            return 0;
        }

        private static int _ASM_SLLV(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.GPr[instruction.Rd].u64 = unchecked((ulong)(long)(int)(cpu.GPr[instruction.Rt].u32 << (int)(cpu.GPr[instruction.Rs].u32 & 31)));
            return 0;
        }

        private static int _ASM_SLT(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.GPr[instruction.Rd].u64 = cpu.GPr[instruction.Rs].s64 < cpu.GPr[instruction.Rt].s64 ? 1UL : 0;
            return 0;
        }

        private static int _ASM_SLTI(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.GPr[instruction.Rt].u64 = cpu.GPr[instruction.Rs].s64 < instruction.Imm ? 1UL : 0;
            return 0;
        }

        private static int _ASM_SLTIU(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.GPr[instruction.Rt].u64 = cpu.GPr[instruction.Rs].u64 < unchecked((ulong)(long)instruction.Imm) ? 1UL : 0;
            return 0;
        }

        private static int _ASM_SLTU(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.GPr[instruction.Rd].u64 = cpu.GPr[instruction.Rs].u64 < cpu.GPr[instruction.Rt].u64 ? 1UL : 0;
            return 0;
        }

        private static int _ASM_SRA(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.GPr[instruction.Rd].u64 = unchecked((ulong)(long)(int)(cpu.GPr[instruction.Rt].s32 >> instruction.Sa));
            return 0;
        }

        private static int _ASM_SRAV(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.GPr[instruction.Rd].u64 = unchecked((ulong)(long)(int)(cpu.GPr[instruction.Rt].s32 >> (int)(cpu.GPr[instruction.Rs].u32 & 31)));
            return 0;
        }

        private static int _ASM_SRL(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.GPr[instruction.Rd].u64 = unchecked((ulong)(long)(int)(cpu.GPr[instruction.Rt].u32 >> instruction.Sa));
            return 0;
        }

        private static int _ASM_SRLV(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.GPr[instruction.Rd].u64 = unchecked((ulong)(long)(int)(cpu.GPr[instruction.Rt].u32 >> (int)(cpu.GPr[instruction.Rs].u32 & 31)));
            return 0;
        }

        private static int _ASM_SUB(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            long value = (long)cpu.GPr[instruction.Rs].s32 - cpu.GPr[instruction.Rt].s32;
            if (value < int.MinValue || value > int.MaxValue)
                return Overflow;

            cpu.GPr[instruction.Rd].u64 = unchecked((ulong)(long)value);
            return 0;
        }

        private static int _ASM_SUBU(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.GPr[instruction.Rd].u64 = unchecked((ulong)(long)(int)(cpu.GPr[instruction.Rs].u32 - cpu.GPr[instruction.Rt].u32));
            return 0;
        }

        private static int _ASM_SW(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong address = unchecked(cpu.GPr[instruction.Rs].u64 + (ulong)(long)instruction.Imm);
            return cpu.bus.Write_CPU(cpu, address, instruction.Rt, 32);
        }

        private static int _ASM_SWL(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong address = unchecked(cpu.GPr[instruction.Rs].u64 + (ulong)(long)instruction.Imm);
            int result = cpu.bus.Read_CPU(cpu, address & ~3UL, DATA, 32);
            if (result != 0)
            {
                if (result == AddressLoad)
                    cpu.CPr[BadVAddr] = address;
                return result == AddressLoad ? AddressStore : result;
            }

            int shift = (int)(address & 3) * 8;
            uint preserved = shift == 0 ? 0 : cpu.GPr[DATA].u32 & (uint.MaxValue << (32 - shift));
            cpu.GPr[DATA].u64 = (cpu.GPr[instruction.Rt].u32 >> shift) | preserved;
            return cpu.bus.Write_CPU(cpu, address & ~3UL, DATA, 32);
        }

        private static int _ASM_SWR(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            ulong address = unchecked(cpu.GPr[instruction.Rs].u64 + (ulong)(long)instruction.Imm);
            int result = cpu.bus.Read_CPU(cpu, address & ~3UL, DATA, 32);
            if (result != 0)
            {
                if (result == AddressLoad)
                    cpu.CPr[BadVAddr] = address;
                return result == AddressLoad ? AddressStore : result;
            }

            int shift = (3 - (int)(address & 3)) * 8;
            uint preserved = shift == 0 ? 0 : cpu.GPr[DATA].u32 & (uint.MaxValue >> (32 - shift));
            cpu.GPr[DATA].u64 = (cpu.GPr[instruction.Rt].u32 << shift) | preserved;
            return cpu.bus.Write_CPU(cpu, address & ~3UL, DATA, 32);
        }

        private static int _ASM_SYNC(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            // This interpreter completes each memory access before the next instruction.
            return 0;
        }

        private static int _ASM_SYSCALL(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            return Syscall;
        }

        private static int _ASM_TEQ(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            return cpu.GPr[instruction.Rs].s64 == cpu.GPr[instruction.Rt].s64 ? Trap : 0;
        }

        private static int _ASM_TEQI(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            return cpu.GPr[instruction.Rs].s64 == instruction.Imm ? Trap : 0;
        }

        private static int _ASM_TGE(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            return cpu.GPr[instruction.Rs].s64 >= cpu.GPr[instruction.Rt].s64 ? Trap : 0;
        }

        private static int _ASM_TGEI(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            return cpu.GPr[instruction.Rs].s64 >= instruction.Imm ? Trap : 0;
        }

        private static int _ASM_TGEIU(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            return cpu.GPr[instruction.Rs].u64 >= unchecked((ulong)(long)instruction.Imm) ? Trap : 0;
        }

        private static int _ASM_TGEU(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            return cpu.GPr[instruction.Rs].u64 >= cpu.GPr[instruction.Rt].u64 ? Trap : 0;
        }

        private static int _ASM_TLT(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            return cpu.GPr[instruction.Rs].s64 < cpu.GPr[instruction.Rt].s64 ? Trap : 0;
        }

        private static int _ASM_TLTI(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            return cpu.GPr[instruction.Rs].s64 < instruction.Imm ? Trap : 0;
        }

        private static int _ASM_TLTIU(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            return cpu.GPr[instruction.Rs].u64 < unchecked((ulong)(long)instruction.Imm) ? Trap : 0;
        }

        private static int _ASM_TLTU(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            return cpu.GPr[instruction.Rs].u64 < cpu.GPr[instruction.Rt].u64 ? Trap : 0;
        }

        private static int _ASM_TNE(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            return cpu.GPr[instruction.Rs].s64 != cpu.GPr[instruction.Rt].s64 ? Trap : 0;
        }

        private static int _ASM_TNEI(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            return cpu.GPr[instruction.Rs].s64 != instruction.Imm ? Trap : 0;
        }

        private static int _ASM_XOR(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.GPr[instruction.Rd].u64 = cpu.GPr[instruction.Rs].u64 ^ cpu.GPr[instruction.Rt].u64;
            return 0;
        }

        private static int _ASM_XORI(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            cpu.GPr[instruction.Rt].u64 = cpu.GPr[instruction.Rs].u64 ^ instruction.uImm;
            return 0;
        }
    }
}
