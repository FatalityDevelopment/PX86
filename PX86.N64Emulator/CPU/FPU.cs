namespace PX86.N64Emulator
{
    public sealed unsafe partial class CPU
    {
        // The caches are not emulated. The decoded instruction cache is a host structure
        // that revalidates every fetch against the word in memory (and the recompiler
        // invalidates on the stores and DMA that change code), so CACHE has nothing to drop.
        private static int _ASM_CACHE(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            return 0;
        }

        private static int _ASM_CFC1(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint value = instruction.Fs == 31 ? cpu.runState->FCR31 : instruction.Fs == 0 ? 0x00000511u : 0;
            cpu.GPr[instruction.Rt].u64 = unchecked((ulong)(long)(int)value);
            return 0;
        }

        private static int _ASM_CTC1(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            if (instruction.Fs == 31) cpu.runState->FCR31 = cpu.GPr[instruction.Rt].u32 & 0x0183ffff;
            return 0;
        }

        private static int _ASM_MFC1(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint fpuRead0 = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Fs] :
                cpu.FPU_REGISTERS[instruction.Fs & ~1] >> ((instruction.Fs & 1) << 5));
            cpu.GPr[instruction.Rt].u64 = unchecked((ulong)(long)(int)fpuRead0);
            return 0;
        }

        private static int _ASM_DMFC1(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong fpuRead0 = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1];
            cpu.GPr[instruction.Rt].u64 = fpuRead0;
            return 0;
        }

        private static int _ASM_MTC1(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint fpuWord = cpu.GPr[instruction.Rt].u32;
            int fpuSlot = (cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1;
            int fpuShift = (cpu.CPr[Status] & 0x04000000UL) != 0 ? 0 : (instruction.Fs & 1) << 5;
            ulong fpuMask = 0xffffffffUL << fpuShift;
            cpu.FPU_REGISTERS[fpuSlot] = (cpu.FPU_REGISTERS[fpuSlot] & ~fpuMask) | ((ulong)fpuWord << fpuShift);
            return 0;
        }

        private static int _ASM_DMTC1(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1] = cpu.GPr[instruction.Rt].u64;
            return 0;
        }

        private static int _ASM_BC1F(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            bool taken = ((cpu.runState->FCR31 & 0x00800000u) != 0) == false;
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

        private static int _ASM_BC1FL(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            bool taken = ((cpu.runState->FCR31 & 0x00800000u) != 0) == false;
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

        private static int _ASM_BC1T(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            bool taken = ((cpu.runState->FCR31 & 0x00800000u) != 0) == true;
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

        private static int _ASM_BC1TL(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            bool taken = ((cpu.runState->FCR31 & 0x00800000u) != 0) == true;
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

        private static int _ASM_LWC1(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong address = unchecked(cpu.GPr[instruction.Rs].u64 + (ulong)(long)instruction.Imm);
            int result = cpu.bus.Read_CPU(cpu, address, DATA, 32);
            if (result != 0) return result;
            uint fpuWord = cpu.GPr[DATA].u32;
            int fpuSlot = (cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Rt : instruction.Rt & ~1;
            int fpuShift = (cpu.CPr[Status] & 0x04000000UL) != 0 ? 0 : (instruction.Rt & 1) << 5;
            ulong fpuMask = 0xffffffffUL << fpuShift;
            cpu.FPU_REGISTERS[fpuSlot] = (cpu.FPU_REGISTERS[fpuSlot] & ~fpuMask) | ((ulong)fpuWord << fpuShift);
            return 0;
        }

        private static int _ASM_LDC1(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong address = unchecked(cpu.GPr[instruction.Rs].u64 + (ulong)(long)instruction.Imm);
            int result = cpu.bus.Read_CPU(cpu, address, DATA, 64);
            if (result != 0) return result;
            cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Rt : instruction.Rt & ~1] = cpu.GPr[DATA].u64;
            return 0;
        }

        private static int _ASM_SWC1(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint fpuRead0 = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Rt] :
                cpu.FPU_REGISTERS[instruction.Rt & ~1] >> ((instruction.Rt & 1) << 5));
            ulong address = unchecked(cpu.GPr[instruction.Rs].u64 + (ulong)(long)instruction.Imm);
            cpu.GPr[DATA].u64 = fpuRead0;
            return cpu.bus.Write_CPU(cpu, address, DATA, 32);
        }

        private static int _ASM_SDC1(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong fpuRead0 = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Rt : instruction.Rt & ~1];
            ulong address = unchecked(cpu.GPr[instruction.Rs].u64 + (ulong)(long)instruction.Imm);
            cpu.GPr[DATA].u64 = fpuRead0;
            return cpu.bus.Write_CPU(cpu, address, DATA, 64);
        }

        private static int _ASM_ABS_S(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint rawValue = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Fs] :
                cpu.FPU_REGISTERS[instruction.Fs & ~1] >> ((instruction.Fs & 1) << 5));
            int slot = (cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1;
            int shift = (cpu.CPr[Status] & 0x04000000UL) != 0 ? 0 : (instruction.Fd & 1) << 5;
            ulong mask = 0xffffffffUL << shift;
            cpu.FPU_REGISTERS[slot] = (cpu.FPU_REGISTERS[slot] & ~mask) | ((ulong)(rawValue & 0x7fffffffu) << shift);
            return 0;
        }

        private static int _ASM_NEG_S(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint rawValue = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Fs] :
                cpu.FPU_REGISTERS[instruction.Fs & ~1] >> ((instruction.Fs & 1) << 5));
            int slot = (cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1;
            int shift = (cpu.CPr[Status] & 0x04000000UL) != 0 ? 0 : (instruction.Fd & 1) << 5;
            ulong mask = 0xffffffffUL << shift;
            cpu.FPU_REGISTERS[slot] = (cpu.FPU_REGISTERS[slot] & ~mask) | ((ulong)(rawValue ^ 0x80000000u) << shift);
            return 0;
        }

        private static int _ASM_MOV_S(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint rawValue = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Fs] :
                cpu.FPU_REGISTERS[instruction.Fs & ~1] >> ((instruction.Fs & 1) << 5));
            int slot = (cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1;
            int shift = (cpu.CPr[Status] & 0x04000000UL) != 0 ? 0 : (instruction.Fd & 1) << 5;
            ulong mask = 0xffffffffUL << shift;
            cpu.FPU_REGISTERS[slot] = (cpu.FPU_REGISTERS[slot] & ~mask) | ((ulong)(rawValue) << shift);
            return 0;
        }

        private static int _ASM_SQRT_S(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint aBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Fs] :
                cpu.FPU_REGISTERS[instruction.Fs & ~1] >> ((instruction.Fs & 1) << 5));
            float a = *(float*)&aBits;
            float fpuValue = (float)(Math.Sqrt(a));
            uint fpuWord = *(uint*)&fpuValue;
            int fpuSlot = (cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1;
            int fpuShift = (cpu.CPr[Status] & 0x04000000UL) != 0 ? 0 : (instruction.Fd & 1) << 5;
            ulong fpuMask = 0xffffffffUL << fpuShift;
            cpu.FPU_REGISTERS[fpuSlot] = (cpu.FPU_REGISTERS[fpuSlot] & ~fpuMask) | ((ulong)fpuWord << fpuShift);
            return 0;
        }

        private static int _ASM_ADD_S(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint aBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Fs] :
                cpu.FPU_REGISTERS[instruction.Fs & ~1] >> ((instruction.Fs & 1) << 5));
            float a = *(float*)&aBits;
            uint bBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Ft] :
                cpu.FPU_REGISTERS[instruction.Ft & ~1] >> ((instruction.Ft & 1) << 5));
            float b = *(float*)&bBits;
            float fpuValue = a + b;
            uint fpuWord = *(uint*)&fpuValue;
            int fpuSlot = (cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1;
            int fpuShift = (cpu.CPr[Status] & 0x04000000UL) != 0 ? 0 : (instruction.Fd & 1) << 5;
            ulong fpuMask = 0xffffffffUL << fpuShift;
            cpu.FPU_REGISTERS[fpuSlot] = (cpu.FPU_REGISTERS[fpuSlot] & ~fpuMask) | ((ulong)fpuWord << fpuShift);
            return 0;
        }

        private static int _ASM_SUB_S(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint aBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Fs] :
                cpu.FPU_REGISTERS[instruction.Fs & ~1] >> ((instruction.Fs & 1) << 5));
            float a = *(float*)&aBits;
            uint bBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Ft] :
                cpu.FPU_REGISTERS[instruction.Ft & ~1] >> ((instruction.Ft & 1) << 5));
            float b = *(float*)&bBits;
            float fpuValue = a - b;
            uint fpuWord = *(uint*)&fpuValue;
            int fpuSlot = (cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1;
            int fpuShift = (cpu.CPr[Status] & 0x04000000UL) != 0 ? 0 : (instruction.Fd & 1) << 5;
            ulong fpuMask = 0xffffffffUL << fpuShift;
            cpu.FPU_REGISTERS[fpuSlot] = (cpu.FPU_REGISTERS[fpuSlot] & ~fpuMask) | ((ulong)fpuWord << fpuShift);
            return 0;
        }

        private static int _ASM_MUL_S(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint aBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Fs] :
                cpu.FPU_REGISTERS[instruction.Fs & ~1] >> ((instruction.Fs & 1) << 5));
            float a = *(float*)&aBits;
            uint bBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Ft] :
                cpu.FPU_REGISTERS[instruction.Ft & ~1] >> ((instruction.Ft & 1) << 5));
            float b = *(float*)&bBits;
            float fpuValue = a * b;
            uint fpuWord = *(uint*)&fpuValue;
            int fpuSlot = (cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1;
            int fpuShift = (cpu.CPr[Status] & 0x04000000UL) != 0 ? 0 : (instruction.Fd & 1) << 5;
            ulong fpuMask = 0xffffffffUL << fpuShift;
            cpu.FPU_REGISTERS[fpuSlot] = (cpu.FPU_REGISTERS[fpuSlot] & ~fpuMask) | ((ulong)fpuWord << fpuShift);
            return 0;
        }

        private static int _ASM_DIV_S(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint aBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Fs] :
                cpu.FPU_REGISTERS[instruction.Fs & ~1] >> ((instruction.Fs & 1) << 5));
            float a = *(float*)&aBits;
            uint bBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Ft] :
                cpu.FPU_REGISTERS[instruction.Ft & ~1] >> ((instruction.Ft & 1) << 5));
            float b = *(float*)&bBits;
            float fpuValue = a / b;
            uint fpuWord = *(uint*)&fpuValue;
            int fpuSlot = (cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1;
            int fpuShift = (cpu.CPr[Status] & 0x04000000UL) != 0 ? 0 : (instruction.Fd & 1) << 5;
            ulong fpuMask = 0xffffffffUL << fpuShift;
            cpu.FPU_REGISTERS[fpuSlot] = (cpu.FPU_REGISTERS[fpuSlot] & ~fpuMask) | ((ulong)fpuWord << fpuShift);
            return 0;
        }

        private static int _ASM_C_F_S(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            cpu.runState->FCR31 &= ~0x00800000u;
            return 0;
        }

        private static int _ASM_C_UN_S(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint aBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Fs] :
                cpu.FPU_REGISTERS[instruction.Fs & ~1] >> ((instruction.Fs & 1) << 5));
            float a = *(float*)&aBits;
            uint bBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Ft] :
                cpu.FPU_REGISTERS[instruction.Ft & ~1] >> ((instruction.Ft & 1) << 5));
            float b = *(float*)&bBits;
            if (float.IsNaN(a) || float.IsNaN(b)) cpu.runState->FCR31 |= 0x00800000u;
            else cpu.runState->FCR31 &= ~0x00800000u;
            return 0;
        }

        private static int _ASM_C_EQ_S(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint aBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Fs] :
                cpu.FPU_REGISTERS[instruction.Fs & ~1] >> ((instruction.Fs & 1) << 5));
            float a = *(float*)&aBits;
            uint bBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Ft] :
                cpu.FPU_REGISTERS[instruction.Ft & ~1] >> ((instruction.Ft & 1) << 5));
            float b = *(float*)&bBits;
            if (a == b) cpu.runState->FCR31 |= 0x00800000u;
            else cpu.runState->FCR31 &= ~0x00800000u;
            return 0;
        }

        private static int _ASM_C_UEQ_S(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint aBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Fs] :
                cpu.FPU_REGISTERS[instruction.Fs & ~1] >> ((instruction.Fs & 1) << 5));
            float a = *(float*)&aBits;
            uint bBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Ft] :
                cpu.FPU_REGISTERS[instruction.Ft & ~1] >> ((instruction.Ft & 1) << 5));
            float b = *(float*)&bBits;
            if (float.IsNaN(a) || float.IsNaN(b) || a == b) cpu.runState->FCR31 |= 0x00800000u;
            else cpu.runState->FCR31 &= ~0x00800000u;
            return 0;
        }

        private static int _ASM_C_OLT_S(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint aBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Fs] :
                cpu.FPU_REGISTERS[instruction.Fs & ~1] >> ((instruction.Fs & 1) << 5));
            float a = *(float*)&aBits;
            uint bBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Ft] :
                cpu.FPU_REGISTERS[instruction.Ft & ~1] >> ((instruction.Ft & 1) << 5));
            float b = *(float*)&bBits;
            if (a < b) cpu.runState->FCR31 |= 0x00800000u;
            else cpu.runState->FCR31 &= ~0x00800000u;
            return 0;
        }

        private static int _ASM_C_ULT_S(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint aBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Fs] :
                cpu.FPU_REGISTERS[instruction.Fs & ~1] >> ((instruction.Fs & 1) << 5));
            float a = *(float*)&aBits;
            uint bBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Ft] :
                cpu.FPU_REGISTERS[instruction.Ft & ~1] >> ((instruction.Ft & 1) << 5));
            float b = *(float*)&bBits;
            if (float.IsNaN(a) || float.IsNaN(b) || a < b) cpu.runState->FCR31 |= 0x00800000u;
            else cpu.runState->FCR31 &= ~0x00800000u;
            return 0;
        }

        private static int _ASM_C_OLE_S(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint aBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Fs] :
                cpu.FPU_REGISTERS[instruction.Fs & ~1] >> ((instruction.Fs & 1) << 5));
            float a = *(float*)&aBits;
            uint bBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Ft] :
                cpu.FPU_REGISTERS[instruction.Ft & ~1] >> ((instruction.Ft & 1) << 5));
            float b = *(float*)&bBits;
            if (a <= b) cpu.runState->FCR31 |= 0x00800000u;
            else cpu.runState->FCR31 &= ~0x00800000u;
            return 0;
        }

        private static int _ASM_C_ULE_S(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint aBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Fs] :
                cpu.FPU_REGISTERS[instruction.Fs & ~1] >> ((instruction.Fs & 1) << 5));
            float a = *(float*)&aBits;
            uint bBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Ft] :
                cpu.FPU_REGISTERS[instruction.Ft & ~1] >> ((instruction.Ft & 1) << 5));
            float b = *(float*)&bBits;
            if (float.IsNaN(a) || float.IsNaN(b) || a <= b) cpu.runState->FCR31 |= 0x00800000u;
            else cpu.runState->FCR31 &= ~0x00800000u;
            return 0;
        }

        private static int _ASM_C_SF_S(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            cpu.runState->FCR31 &= ~0x00800000u;
            return 0;
        }

        private static int _ASM_C_NGLE_S(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint aBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Fs] :
                cpu.FPU_REGISTERS[instruction.Fs & ~1] >> ((instruction.Fs & 1) << 5));
            float a = *(float*)&aBits;
            uint bBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Ft] :
                cpu.FPU_REGISTERS[instruction.Ft & ~1] >> ((instruction.Ft & 1) << 5));
            float b = *(float*)&bBits;
            if (float.IsNaN(a) || float.IsNaN(b)) cpu.runState->FCR31 |= 0x00800000u;
            else cpu.runState->FCR31 &= ~0x00800000u;
            return 0;
        }

        private static int _ASM_C_SEQ_S(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint aBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Fs] :
                cpu.FPU_REGISTERS[instruction.Fs & ~1] >> ((instruction.Fs & 1) << 5));
            float a = *(float*)&aBits;
            uint bBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Ft] :
                cpu.FPU_REGISTERS[instruction.Ft & ~1] >> ((instruction.Ft & 1) << 5));
            float b = *(float*)&bBits;
            if (a == b) cpu.runState->FCR31 |= 0x00800000u;
            else cpu.runState->FCR31 &= ~0x00800000u;
            return 0;
        }

        private static int _ASM_C_NGL_S(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint aBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Fs] :
                cpu.FPU_REGISTERS[instruction.Fs & ~1] >> ((instruction.Fs & 1) << 5));
            float a = *(float*)&aBits;
            uint bBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Ft] :
                cpu.FPU_REGISTERS[instruction.Ft & ~1] >> ((instruction.Ft & 1) << 5));
            float b = *(float*)&bBits;
            if (float.IsNaN(a) || float.IsNaN(b) || a == b) cpu.runState->FCR31 |= 0x00800000u;
            else cpu.runState->FCR31 &= ~0x00800000u;
            return 0;
        }

        private static int _ASM_C_LT_S(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint aBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Fs] :
                cpu.FPU_REGISTERS[instruction.Fs & ~1] >> ((instruction.Fs & 1) << 5));
            float a = *(float*)&aBits;
            uint bBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Ft] :
                cpu.FPU_REGISTERS[instruction.Ft & ~1] >> ((instruction.Ft & 1) << 5));
            float b = *(float*)&bBits;
            if (a < b) cpu.runState->FCR31 |= 0x00800000u;
            else cpu.runState->FCR31 &= ~0x00800000u;
            return 0;
        }

        private static int _ASM_C_NGE_S(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint aBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Fs] :
                cpu.FPU_REGISTERS[instruction.Fs & ~1] >> ((instruction.Fs & 1) << 5));
            float a = *(float*)&aBits;
            uint bBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Ft] :
                cpu.FPU_REGISTERS[instruction.Ft & ~1] >> ((instruction.Ft & 1) << 5));
            float b = *(float*)&bBits;
            if (float.IsNaN(a) || float.IsNaN(b) || a < b) cpu.runState->FCR31 |= 0x00800000u;
            else cpu.runState->FCR31 &= ~0x00800000u;
            return 0;
        }

        private static int _ASM_C_LE_S(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint aBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Fs] :
                cpu.FPU_REGISTERS[instruction.Fs & ~1] >> ((instruction.Fs & 1) << 5));
            float a = *(float*)&aBits;
            uint bBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Ft] :
                cpu.FPU_REGISTERS[instruction.Ft & ~1] >> ((instruction.Ft & 1) << 5));
            float b = *(float*)&bBits;
            if (a <= b) cpu.runState->FCR31 |= 0x00800000u;
            else cpu.runState->FCR31 &= ~0x00800000u;
            return 0;
        }

        private static int _ASM_C_NGT_S(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint aBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Fs] :
                cpu.FPU_REGISTERS[instruction.Fs & ~1] >> ((instruction.Fs & 1) << 5));
            float a = *(float*)&aBits;
            uint bBits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Ft] :
                cpu.FPU_REGISTERS[instruction.Ft & ~1] >> ((instruction.Ft & 1) << 5));
            float b = *(float*)&bBits;
            if (float.IsNaN(a) || float.IsNaN(b) || a <= b) cpu.runState->FCR31 |= 0x00800000u;
            else cpu.runState->FCR31 &= ~0x00800000u;
            return 0;
        }

        private static int _ASM_ROUND_W_S(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint fpuRead0Bits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Fs] :
                cpu.FPU_REGISTERS[instruction.Fs & ~1] >> ((instruction.Fs & 1) << 5));
            float fpuRead0 = *(float*)&fpuRead0Bits;
            double value = fpuRead0;
            double result = Math.Round(value, MidpointRounding.ToEven);
            uint fpuWord = (uint)unchecked((int)result);
            int fpuSlot = (cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1;
            int fpuShift = (cpu.CPr[Status] & 0x04000000UL) != 0 ? 0 : (instruction.Fd & 1) << 5;
            ulong fpuMask = 0xffffffffUL << fpuShift;
            cpu.FPU_REGISTERS[fpuSlot] = (cpu.FPU_REGISTERS[fpuSlot] & ~fpuMask) | ((ulong)fpuWord << fpuShift);
            return 0;
        }

        private static int _ASM_ROUND_L_S(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint fpuRead0Bits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Fs] :
                cpu.FPU_REGISTERS[instruction.Fs & ~1] >> ((instruction.Fs & 1) << 5));
            float fpuRead0 = *(float*)&fpuRead0Bits;
            double value = fpuRead0;
            double result = Math.Round(value, MidpointRounding.ToEven);
            cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1] = (ulong)unchecked((long)result);
            return 0;
        }

        private static int _ASM_TRUNC_W_S(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint fpuRead0Bits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Fs] :
                cpu.FPU_REGISTERS[instruction.Fs & ~1] >> ((instruction.Fs & 1) << 5));
            float fpuRead0 = *(float*)&fpuRead0Bits;
            double value = fpuRead0;
            double result = Math.Truncate(value);
            uint fpuWord = (uint)unchecked((int)result);
            int fpuSlot = (cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1;
            int fpuShift = (cpu.CPr[Status] & 0x04000000UL) != 0 ? 0 : (instruction.Fd & 1) << 5;
            ulong fpuMask = 0xffffffffUL << fpuShift;
            cpu.FPU_REGISTERS[fpuSlot] = (cpu.FPU_REGISTERS[fpuSlot] & ~fpuMask) | ((ulong)fpuWord << fpuShift);
            return 0;
        }

        private static int _ASM_TRUNC_L_S(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint fpuRead0Bits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Fs] :
                cpu.FPU_REGISTERS[instruction.Fs & ~1] >> ((instruction.Fs & 1) << 5));
            float fpuRead0 = *(float*)&fpuRead0Bits;
            double value = fpuRead0;
            double result = Math.Truncate(value);
            cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1] = (ulong)unchecked((long)result);
            return 0;
        }

        private static int _ASM_CEIL_W_S(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint fpuRead0Bits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Fs] :
                cpu.FPU_REGISTERS[instruction.Fs & ~1] >> ((instruction.Fs & 1) << 5));
            float fpuRead0 = *(float*)&fpuRead0Bits;
            double value = fpuRead0;
            double result = Math.Ceiling(value);
            uint fpuWord = (uint)unchecked((int)result);
            int fpuSlot = (cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1;
            int fpuShift = (cpu.CPr[Status] & 0x04000000UL) != 0 ? 0 : (instruction.Fd & 1) << 5;
            ulong fpuMask = 0xffffffffUL << fpuShift;
            cpu.FPU_REGISTERS[fpuSlot] = (cpu.FPU_REGISTERS[fpuSlot] & ~fpuMask) | ((ulong)fpuWord << fpuShift);
            return 0;
        }

        private static int _ASM_CEIL_L_S(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint fpuRead0Bits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Fs] :
                cpu.FPU_REGISTERS[instruction.Fs & ~1] >> ((instruction.Fs & 1) << 5));
            float fpuRead0 = *(float*)&fpuRead0Bits;
            double value = fpuRead0;
            double result = Math.Ceiling(value);
            cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1] = (ulong)unchecked((long)result);
            return 0;
        }

        private static int _ASM_FLOOR_W_S(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint fpuRead0Bits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Fs] :
                cpu.FPU_REGISTERS[instruction.Fs & ~1] >> ((instruction.Fs & 1) << 5));
            float fpuRead0 = *(float*)&fpuRead0Bits;
            double value = fpuRead0;
            double result = Math.Floor(value);
            uint fpuWord = (uint)unchecked((int)result);
            int fpuSlot = (cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1;
            int fpuShift = (cpu.CPr[Status] & 0x04000000UL) != 0 ? 0 : (instruction.Fd & 1) << 5;
            ulong fpuMask = 0xffffffffUL << fpuShift;
            cpu.FPU_REGISTERS[fpuSlot] = (cpu.FPU_REGISTERS[fpuSlot] & ~fpuMask) | ((ulong)fpuWord << fpuShift);
            return 0;
        }

        private static int _ASM_FLOOR_L_S(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint fpuRead0Bits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Fs] :
                cpu.FPU_REGISTERS[instruction.Fs & ~1] >> ((instruction.Fs & 1) << 5));
            float fpuRead0 = *(float*)&fpuRead0Bits;
            double value = fpuRead0;
            double result = Math.Floor(value);
            cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1] = (ulong)unchecked((long)result);
            return 0;
        }

        private static int _ASM_CVT_W_S(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint fpuRead0Bits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Fs] :
                cpu.FPU_REGISTERS[instruction.Fs & ~1] >> ((instruction.Fs & 1) << 5));
            float fpuRead0 = *(float*)&fpuRead0Bits;
            double value = fpuRead0;
            double result = ((cpu.runState->FCR31 & 3u) switch
            {
                1 => Math.Truncate(value),
                2 => Math.Ceiling(value),
                3 => Math.Floor(value),
                _ => Math.Round(value, MidpointRounding.ToEven)
            });
            uint fpuWord = (uint)unchecked((int)result);
            int fpuSlot = (cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1;
            int fpuShift = (cpu.CPr[Status] & 0x04000000UL) != 0 ? 0 : (instruction.Fd & 1) << 5;
            ulong fpuMask = 0xffffffffUL << fpuShift;
            cpu.FPU_REGISTERS[fpuSlot] = (cpu.FPU_REGISTERS[fpuSlot] & ~fpuMask) | ((ulong)fpuWord << fpuShift);
            return 0;
        }

        private static int _ASM_CVT_L_S(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint fpuRead0Bits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Fs] :
                cpu.FPU_REGISTERS[instruction.Fs & ~1] >> ((instruction.Fs & 1) << 5));
            float fpuRead0 = *(float*)&fpuRead0Bits;
            double value = fpuRead0;
            double result = ((cpu.runState->FCR31 & 3u) switch
            {
                1 => Math.Truncate(value),
                2 => Math.Ceiling(value),
                3 => Math.Floor(value),
                _ => Math.Round(value, MidpointRounding.ToEven)
            });
            cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1] = (ulong)unchecked((long)result);
            return 0;
        }

        private static int _ASM_CVT_D_S(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint fpuRead0Bits = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Fs] :
                cpu.FPU_REGISTERS[instruction.Fs & ~1] >> ((instruction.Fs & 1) << 5));
            float fpuRead0 = *(float*)&fpuRead0Bits;
            double fpuValue = (double)fpuRead0;
            cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1] = *(ulong*)&fpuValue;
            return 0;
        }

        private static int _ASM_ABS_D(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong rawValue = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1];
            cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1] = rawValue & 0x7fffffffffffffffUL;
            return 0;
        }

        private static int _ASM_NEG_D(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong rawValue = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1];
            cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1] = rawValue ^ 0x8000000000000000UL;
            return 0;
        }

        private static int _ASM_MOV_D(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong rawValue = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1];
            cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1] = rawValue;
            return 0;
        }

        private static int _ASM_SQRT_D(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong aBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1];
            double a = *(double*)&aBits;
            double fpuValue = (double)(Math.Sqrt(a));
            cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1] = *(ulong*)&fpuValue;
            return 0;
        }

        private static int _ASM_ADD_D(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong aBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1];
            double a = *(double*)&aBits;
            ulong bBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Ft : instruction.Ft & ~1];
            double b = *(double*)&bBits;
            double fpuValue = a + b;
            cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1] = *(ulong*)&fpuValue;
            return 0;
        }

        private static int _ASM_SUB_D(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong aBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1];
            double a = *(double*)&aBits;
            ulong bBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Ft : instruction.Ft & ~1];
            double b = *(double*)&bBits;
            double fpuValue = a - b;
            cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1] = *(ulong*)&fpuValue;
            return 0;
        }

        private static int _ASM_MUL_D(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong aBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1];
            double a = *(double*)&aBits;
            ulong bBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Ft : instruction.Ft & ~1];
            double b = *(double*)&bBits;
            double fpuValue = a * b;
            cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1] = *(ulong*)&fpuValue;
            return 0;
        }

        private static int _ASM_DIV_D(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong aBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1];
            double a = *(double*)&aBits;
            ulong bBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Ft : instruction.Ft & ~1];
            double b = *(double*)&bBits;
            double fpuValue = a / b;
            cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1] = *(ulong*)&fpuValue;
            return 0;
        }

        private static int _ASM_C_F_D(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            cpu.runState->FCR31 &= ~0x00800000u;
            return 0;
        }

        private static int _ASM_C_UN_D(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong aBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1];
            double a = *(double*)&aBits;
            ulong bBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Ft : instruction.Ft & ~1];
            double b = *(double*)&bBits;
            if (double.IsNaN(a) || double.IsNaN(b)) cpu.runState->FCR31 |= 0x00800000u;
            else cpu.runState->FCR31 &= ~0x00800000u;
            return 0;
        }

        private static int _ASM_C_EQ_D(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong aBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1];
            double a = *(double*)&aBits;
            ulong bBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Ft : instruction.Ft & ~1];
            double b = *(double*)&bBits;
            if (a == b) cpu.runState->FCR31 |= 0x00800000u;
            else cpu.runState->FCR31 &= ~0x00800000u;
            return 0;
        }

        private static int _ASM_C_UEQ_D(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong aBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1];
            double a = *(double*)&aBits;
            ulong bBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Ft : instruction.Ft & ~1];
            double b = *(double*)&bBits;
            if (double.IsNaN(a) || double.IsNaN(b) || a == b) cpu.runState->FCR31 |= 0x00800000u;
            else cpu.runState->FCR31 &= ~0x00800000u;
            return 0;
        }

        private static int _ASM_C_OLT_D(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong aBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1];
            double a = *(double*)&aBits;
            ulong bBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Ft : instruction.Ft & ~1];
            double b = *(double*)&bBits;
            if (a < b) cpu.runState->FCR31 |= 0x00800000u;
            else cpu.runState->FCR31 &= ~0x00800000u;
            return 0;
        }

        private static int _ASM_C_ULT_D(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong aBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1];
            double a = *(double*)&aBits;
            ulong bBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Ft : instruction.Ft & ~1];
            double b = *(double*)&bBits;
            if (double.IsNaN(a) || double.IsNaN(b) || a < b) cpu.runState->FCR31 |= 0x00800000u;
            else cpu.runState->FCR31 &= ~0x00800000u;
            return 0;
        }

        private static int _ASM_C_OLE_D(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong aBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1];
            double a = *(double*)&aBits;
            ulong bBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Ft : instruction.Ft & ~1];
            double b = *(double*)&bBits;
            if (a <= b) cpu.runState->FCR31 |= 0x00800000u;
            else cpu.runState->FCR31 &= ~0x00800000u;
            return 0;
        }

        private static int _ASM_C_ULE_D(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong aBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1];
            double a = *(double*)&aBits;
            ulong bBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Ft : instruction.Ft & ~1];
            double b = *(double*)&bBits;
            if (double.IsNaN(a) || double.IsNaN(b) || a <= b) cpu.runState->FCR31 |= 0x00800000u;
            else cpu.runState->FCR31 &= ~0x00800000u;
            return 0;
        }

        private static int _ASM_C_SF_D(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            cpu.runState->FCR31 &= ~0x00800000u;
            return 0;
        }

        private static int _ASM_C_NGLE_D(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong aBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1];
            double a = *(double*)&aBits;
            ulong bBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Ft : instruction.Ft & ~1];
            double b = *(double*)&bBits;
            if (double.IsNaN(a) || double.IsNaN(b)) cpu.runState->FCR31 |= 0x00800000u;
            else cpu.runState->FCR31 &= ~0x00800000u;
            return 0;
        }

        private static int _ASM_C_SEQ_D(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong aBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1];
            double a = *(double*)&aBits;
            ulong bBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Ft : instruction.Ft & ~1];
            double b = *(double*)&bBits;
            if (a == b) cpu.runState->FCR31 |= 0x00800000u;
            else cpu.runState->FCR31 &= ~0x00800000u;
            return 0;
        }

        private static int _ASM_C_NGL_D(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong aBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1];
            double a = *(double*)&aBits;
            ulong bBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Ft : instruction.Ft & ~1];
            double b = *(double*)&bBits;
            if (double.IsNaN(a) || double.IsNaN(b) || a == b) cpu.runState->FCR31 |= 0x00800000u;
            else cpu.runState->FCR31 &= ~0x00800000u;
            return 0;
        }

        private static int _ASM_C_LT_D(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong aBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1];
            double a = *(double*)&aBits;
            ulong bBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Ft : instruction.Ft & ~1];
            double b = *(double*)&bBits;
            if (a < b) cpu.runState->FCR31 |= 0x00800000u;
            else cpu.runState->FCR31 &= ~0x00800000u;
            return 0;
        }

        private static int _ASM_C_NGE_D(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong aBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1];
            double a = *(double*)&aBits;
            ulong bBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Ft : instruction.Ft & ~1];
            double b = *(double*)&bBits;
            if (double.IsNaN(a) || double.IsNaN(b) || a < b) cpu.runState->FCR31 |= 0x00800000u;
            else cpu.runState->FCR31 &= ~0x00800000u;
            return 0;
        }

        private static int _ASM_C_LE_D(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong aBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1];
            double a = *(double*)&aBits;
            ulong bBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Ft : instruction.Ft & ~1];
            double b = *(double*)&bBits;
            if (a <= b) cpu.runState->FCR31 |= 0x00800000u;
            else cpu.runState->FCR31 &= ~0x00800000u;
            return 0;
        }

        private static int _ASM_C_NGT_D(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong aBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1];
            double a = *(double*)&aBits;
            ulong bBits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Ft : instruction.Ft & ~1];
            double b = *(double*)&bBits;
            if (double.IsNaN(a) || double.IsNaN(b) || a <= b) cpu.runState->FCR31 |= 0x00800000u;
            else cpu.runState->FCR31 &= ~0x00800000u;
            return 0;
        }

        private static int _ASM_ROUND_W_D(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong fpuRead0Bits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1];
            double fpuRead0 = *(double*)&fpuRead0Bits;
            double value = fpuRead0;
            double result = Math.Round(value, MidpointRounding.ToEven);
            uint fpuWord = (uint)unchecked((int)result);
            int fpuSlot = (cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1;
            int fpuShift = (cpu.CPr[Status] & 0x04000000UL) != 0 ? 0 : (instruction.Fd & 1) << 5;
            ulong fpuMask = 0xffffffffUL << fpuShift;
            cpu.FPU_REGISTERS[fpuSlot] = (cpu.FPU_REGISTERS[fpuSlot] & ~fpuMask) | ((ulong)fpuWord << fpuShift);
            return 0;
        }

        private static int _ASM_ROUND_L_D(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong fpuRead0Bits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1];
            double fpuRead0 = *(double*)&fpuRead0Bits;
            double value = fpuRead0;
            double result = Math.Round(value, MidpointRounding.ToEven);
            cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1] = (ulong)unchecked((long)result);
            return 0;
        }

        private static int _ASM_TRUNC_W_D(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong fpuRead0Bits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1];
            double fpuRead0 = *(double*)&fpuRead0Bits;
            double value = fpuRead0;
            double result = Math.Truncate(value);
            uint fpuWord = (uint)unchecked((int)result);
            int fpuSlot = (cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1;
            int fpuShift = (cpu.CPr[Status] & 0x04000000UL) != 0 ? 0 : (instruction.Fd & 1) << 5;
            ulong fpuMask = 0xffffffffUL << fpuShift;
            cpu.FPU_REGISTERS[fpuSlot] = (cpu.FPU_REGISTERS[fpuSlot] & ~fpuMask) | ((ulong)fpuWord << fpuShift);
            return 0;
        }

        private static int _ASM_TRUNC_L_D(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong fpuRead0Bits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1];
            double fpuRead0 = *(double*)&fpuRead0Bits;
            double value = fpuRead0;
            double result = Math.Truncate(value);
            cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1] = (ulong)unchecked((long)result);
            return 0;
        }

        private static int _ASM_CEIL_W_D(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong fpuRead0Bits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1];
            double fpuRead0 = *(double*)&fpuRead0Bits;
            double value = fpuRead0;
            double result = Math.Ceiling(value);
            uint fpuWord = (uint)unchecked((int)result);
            int fpuSlot = (cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1;
            int fpuShift = (cpu.CPr[Status] & 0x04000000UL) != 0 ? 0 : (instruction.Fd & 1) << 5;
            ulong fpuMask = 0xffffffffUL << fpuShift;
            cpu.FPU_REGISTERS[fpuSlot] = (cpu.FPU_REGISTERS[fpuSlot] & ~fpuMask) | ((ulong)fpuWord << fpuShift);
            return 0;
        }

        private static int _ASM_CEIL_L_D(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong fpuRead0Bits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1];
            double fpuRead0 = *(double*)&fpuRead0Bits;
            double value = fpuRead0;
            double result = Math.Ceiling(value);
            cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1] = (ulong)unchecked((long)result);
            return 0;
        }

        private static int _ASM_FLOOR_W_D(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong fpuRead0Bits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1];
            double fpuRead0 = *(double*)&fpuRead0Bits;
            double value = fpuRead0;
            double result = Math.Floor(value);
            uint fpuWord = (uint)unchecked((int)result);
            int fpuSlot = (cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1;
            int fpuShift = (cpu.CPr[Status] & 0x04000000UL) != 0 ? 0 : (instruction.Fd & 1) << 5;
            ulong fpuMask = 0xffffffffUL << fpuShift;
            cpu.FPU_REGISTERS[fpuSlot] = (cpu.FPU_REGISTERS[fpuSlot] & ~fpuMask) | ((ulong)fpuWord << fpuShift);
            return 0;
        }

        private static int _ASM_FLOOR_L_D(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong fpuRead0Bits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1];
            double fpuRead0 = *(double*)&fpuRead0Bits;
            double value = fpuRead0;
            double result = Math.Floor(value);
            cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1] = (ulong)unchecked((long)result);
            return 0;
        }

        private static int _ASM_CVT_W_D(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong fpuRead0Bits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1];
            double fpuRead0 = *(double*)&fpuRead0Bits;
            double value = fpuRead0;
            double result = ((cpu.runState->FCR31 & 3u) switch
            {
                1 => Math.Truncate(value),
                2 => Math.Ceiling(value),
                3 => Math.Floor(value),
                _ => Math.Round(value, MidpointRounding.ToEven)
            });
            uint fpuWord = (uint)unchecked((int)result);
            int fpuSlot = (cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1;
            int fpuShift = (cpu.CPr[Status] & 0x04000000UL) != 0 ? 0 : (instruction.Fd & 1) << 5;
            ulong fpuMask = 0xffffffffUL << fpuShift;
            cpu.FPU_REGISTERS[fpuSlot] = (cpu.FPU_REGISTERS[fpuSlot] & ~fpuMask) | ((ulong)fpuWord << fpuShift);
            return 0;
        }

        private static int _ASM_CVT_L_D(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong fpuRead0Bits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1];
            double fpuRead0 = *(double*)&fpuRead0Bits;
            double value = fpuRead0;
            double result = ((cpu.runState->FCR31 & 3u) switch
            {
                1 => Math.Truncate(value),
                2 => Math.Ceiling(value),
                3 => Math.Floor(value),
                _ => Math.Round(value, MidpointRounding.ToEven)
            });
            cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1] = (ulong)unchecked((long)result);
            return 0;
        }

        private static int _ASM_CVT_S_D(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong fpuRead0Bits = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1];
            double fpuRead0 = *(double*)&fpuRead0Bits;
            float fpuValue = (float)fpuRead0;
            uint fpuWord = *(uint*)&fpuValue;
            int fpuSlot = (cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1;
            int fpuShift = (cpu.CPr[Status] & 0x04000000UL) != 0 ? 0 : (instruction.Fd & 1) << 5;
            ulong fpuMask = 0xffffffffUL << fpuShift;
            cpu.FPU_REGISTERS[fpuSlot] = (cpu.FPU_REGISTERS[fpuSlot] & ~fpuMask) | ((ulong)fpuWord << fpuShift);
            return 0;
        }

        private static int _ASM_CVT_S_W(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint fpuRead0 = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Fs] :
                cpu.FPU_REGISTERS[instruction.Fs & ~1] >> ((instruction.Fs & 1) << 5));
            float fpuValue = (float)(int)fpuRead0;
            uint fpuWord = *(uint*)&fpuValue;
            int fpuSlot = (cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1;
            int fpuShift = (cpu.CPr[Status] & 0x04000000UL) != 0 ? 0 : (instruction.Fd & 1) << 5;
            ulong fpuMask = 0xffffffffUL << fpuShift;
            cpu.FPU_REGISTERS[fpuSlot] = (cpu.FPU_REGISTERS[fpuSlot] & ~fpuMask) | ((ulong)fpuWord << fpuShift);
            return 0;
        }

        private static int _ASM_CVT_D_W(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            uint fpuRead0 = (uint)((cpu.CPr[Status] & 0x04000000UL) != 0 ?
                cpu.FPU_REGISTERS[instruction.Fs] :
                cpu.FPU_REGISTERS[instruction.Fs & ~1] >> ((instruction.Fs & 1) << 5));
            double fpuValue = (double)(int)fpuRead0;
            cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1] = *(ulong*)&fpuValue;
            return 0;
        }

        private static int _ASM_CVT_S_L(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong fpuRead0 = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1];
            float fpuValue = (float)(long)fpuRead0;
            uint fpuWord = *(uint*)&fpuValue;
            int fpuSlot = (cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1;
            int fpuShift = (cpu.CPr[Status] & 0x04000000UL) != 0 ? 0 : (instruction.Fd & 1) << 5;
            ulong fpuMask = 0xffffffffUL << fpuShift;
            cpu.FPU_REGISTERS[fpuSlot] = (cpu.FPU_REGISTERS[fpuSlot] & ~fpuMask) | ((ulong)fpuWord << fpuShift);
            return 0;
        }

        private static int _ASM_CVT_D_L(CPU cpu, ref VR4300.ICacheEntry instruction)
        {
            if ((cpu.CPr[Status] & 0x20000000UL) == 0)
            {
                cpu.runState->ExceptionCoprocessor = 1;
                return CoprocessorUnusable;
            }
            ulong fpuRead0 = cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fs : instruction.Fs & ~1];
            double fpuValue = (double)(long)fpuRead0;
            cpu.FPU_REGISTERS[(cpu.CPr[Status] & 0x04000000UL) != 0 ? instruction.Fd : instruction.Fd & ~1] = *(ulong*)&fpuValue;
            return 0;
        }

    }
}
