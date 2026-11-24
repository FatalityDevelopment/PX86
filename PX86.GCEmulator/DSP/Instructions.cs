using Assembly = PX86.DSP16;
using PX86.GCEmulator.Memory;
using ICacheEntry = PX86.DSP16.ICacheEntry;

namespace PX86.GCEmulator.DSP
{
    public unsafe partial class DSP
    {

        // Parallel operations stage only register results. The primary handler
        // reads the original register file before RunX commits these writes.
        private static int _EXT_DR(DSP cpu, ref ICacheEntry op, ref ExtensionResult extension)
        {
            {
                int register = (int)op.ExtReg2;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                uint next = address + wrap;
                uint boundary = (address ^ next) & ((wrap | 1) << 1);
                if (boundary >= wrap + 1)
                    next -= wrap + 1;
                extension.Writes[0] = ((uint)register << 16) | (ushort)next;
            }
            extension.Count = 1;
            return 0;
        }

        private static int _EXT_IR(DSP cpu, ref ICacheEntry op, ref ExtensionResult extension)
        {
            {
                int register = (int)op.ExtReg2;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                uint next = address + 1;
                if ((address ^ next) >= ((wrap | 1) << 1) + 1)
                    next -= wrap + 1;
                extension.Writes[0] = ((uint)register << 16) | (ushort)next;
            }
            extension.Count = 1;
            return 0;
        }

        private static int _EXT_NR(DSP cpu, ref ICacheEntry op, ref ExtensionResult extension)
        {
            {
                int register = (int)op.ExtReg2;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                int step = (short)cpu.R[register + 4];
                uint next = unchecked(address + (uint)step);
                uint boundary = (address ^ next ^ (uint)step) & ((wrap | 1) << 1);
                if (step >= 0)
                {
                    if (boundary >= wrap + 1)
                        next -= wrap + 1;
                }
                else if ((((next + wrap + 1) ^ next) & boundary) < wrap + 1)
                    next += wrap + 1;
                extension.Writes[0] = ((uint)register << 16) | (ushort)next;
            }
            extension.Count = 1;
            return 0;
        }

        private static int _EXT_MV(DSP cpu, ref ICacheEntry op, ref ExtensionResult extension)
        {
            int source = (int)op.ExtReg1;
            ushort value = cpu.R[source];
            if (source >= 30 && (cpu.R[SR] & 0x4000) != 0)
            {
                long accumulator = ((long)(sbyte)cpu.R[source - 14] << 32) |
                    ((long)value << 16) | cpu.R[source - 2];
                if (accumulator > int.MaxValue)
                    value = 0x7FFF;
                if (accumulator < int.MinValue)
                    value = 0x8000;
            }
            extension.Writes[0] = (op.ExtReg0 << 16) | value;
            extension.Count = 1;
            return 0;
        }

        private static int _EXT_S(DSP cpu, ref ICacheEntry op, ref ExtensionResult extension)
        {
            int source = (int)op.ExtReg1;
            ushort value = cpu.R[source];
            if (source >= 30 && (cpu.R[SR] & 0x4000) != 0)
            {
                long accumulator = ((long)(sbyte)cpu.R[source - 14] << 32) |
                    ((long)value << 16) | cpu.R[source - 2];
                if (accumulator > int.MaxValue)
                    value = 0x7FFF;
                if (accumulator < int.MinValue)
                    value = 0x8000;
            }
            int result = cpu.tlb.TLB_Write_DSP(cpu.R[op.ExtReg2], value);
            if (result != 0)
                return result;
            {
                int register = (int)op.ExtReg2;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                uint next = address + 1;
                if ((address ^ next) >= ((wrap | 1) << 1) + 1)
                    next -= wrap + 1;
                extension.Writes[0] = ((uint)register << 16) | (ushort)next;
            }
            extension.Count = 1;
            return 0;
        }

        private static int _EXT_SN(DSP cpu, ref ICacheEntry op, ref ExtensionResult extension)
        {
            int source = (int)op.ExtReg1;
            ushort value = cpu.R[source];
            if (source >= 30 && (cpu.R[SR] & 0x4000) != 0)
            {
                long accumulator = ((long)(sbyte)cpu.R[source - 14] << 32) |
                    ((long)value << 16) | cpu.R[source - 2];
                if (accumulator > int.MaxValue)
                    value = 0x7FFF;
                if (accumulator < int.MinValue)
                    value = 0x8000;
            }
            int result = cpu.tlb.TLB_Write_DSP(cpu.R[op.ExtReg2], value);
            if (result != 0)
                return result;
            {
                int register = (int)op.ExtReg2;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                int step = (short)cpu.R[register + 4];
                uint next = unchecked(address + (uint)step);
                uint boundary = (address ^ next ^ (uint)step) & ((wrap | 1) << 1);
                if (step >= 0)
                {
                    if (boundary >= wrap + 1)
                        next -= wrap + 1;
                }
                else if ((((next + wrap + 1) ^ next) & boundary) < wrap + 1)
                    next += wrap + 1;
                extension.Writes[0] = ((uint)register << 16) | (ushort)next;
            }
            extension.Count = 1;
            return 0;
        }

        private static int _EXT_L(DSP cpu, ref ICacheEntry op, ref ExtensionResult extension)
        {
            int result = cpu.tlb.TLB_Read_DSP(cpu.R[op.ExtReg2], false, out ushort value);
            if (result != 0)
                return result;
            extension.Writes[0] = (op.ExtReg0 << 16) | value;
            extension.Count = 1;
            if (op.ExtReg0 >= 30 && (cpu.R[SR] & 0x4000) != 0)
            {
                extension.Writes[1] = ((op.ExtReg0 - 14) << 16) | (value >= 0x8000 ? 0xFFFFu : 0u);
                extension.Writes[2] = (op.ExtReg0 - 2) << 16;
                extension.Count = 3;
            }
            {
                int register = (int)op.ExtReg2;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                uint next = address + 1;
                if ((address ^ next) >= ((wrap | 1) << 1) + 1)
                    next -= wrap + 1;
                extension.Writes[extension.Count] = ((uint)register << 16) | (ushort)next;
            }
            extension.Count++;
            return 0;
        }

        private static int _EXT_LN(DSP cpu, ref ICacheEntry op, ref ExtensionResult extension)
        {
            int result = cpu.tlb.TLB_Read_DSP(cpu.R[op.ExtReg2], false, out ushort value);
            if (result != 0)
                return result;
            extension.Writes[0] = (op.ExtReg0 << 16) | value;
            extension.Count = 1;
            if (op.ExtReg0 >= 30 && (cpu.R[SR] & 0x4000) != 0)
            {
                extension.Writes[1] = ((op.ExtReg0 - 14) << 16) | (value >= 0x8000 ? 0xFFFFu : 0u);
                extension.Writes[2] = (op.ExtReg0 - 2) << 16;
                extension.Count = 3;
            }
            {
                int register = (int)op.ExtReg2;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                int step = (short)cpu.R[register + 4];
                uint next = unchecked(address + (uint)step);
                uint boundary = (address ^ next ^ (uint)step) & ((wrap | 1) << 1);
                if (step >= 0)
                {
                    if (boundary >= wrap + 1)
                        next -= wrap + 1;
                }
                else if ((((next + wrap + 1) ^ next) & boundary) < wrap + 1)
                    next += wrap + 1;
                extension.Writes[extension.Count] = ((uint)register << 16) | (ushort)next;
            }
            extension.Count++;
            return 0;
        }

        private static int _EXT_LS(DSP cpu, ref ICacheEntry op, ref ExtensionResult extension)
        {
            int source = (int)op.ExtReg1;
            ushort value = cpu.R[source];
            if (source >= 30 && (cpu.R[SR] & 0x4000) != 0)
            {
                long accumulator = ((long)(sbyte)cpu.R[source - 14] << 32) |
                    ((long)value << 16) | cpu.R[source - 2];
                if (accumulator > int.MaxValue)
                    value = 0x7FFF;
                if (accumulator < int.MinValue)
                    value = 0x8000;
            }
            int writeResult = cpu.tlb.TLB_Write_DSP(cpu.R[3], value);
            if (writeResult != 0)
                return writeResult;
            int readResult = cpu.tlb.TLB_Read_DSP(cpu.R[0], false, out ushort loaded);
            if (readResult != 0)
                return readResult;
            extension.Writes[0] = (op.ExtReg0 << 16) | loaded;
            {
                int register = 0;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                uint next = address + 1;
                if ((address ^ next) >= ((wrap | 1) << 1) + 1)
                    next -= wrap + 1;
                extension.Writes[1] = ((uint)register << 16) | (ushort)next;
            }
            {
                int register = 3;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                uint next = address + 1;
                if ((address ^ next) >= ((wrap | 1) << 1) + 1)
                    next -= wrap + 1;
                extension.Writes[2] = ((uint)register << 16) | (ushort)next;
            }
            extension.Count = 3;
            return 0;
        }

        private static int _EXT_SL(DSP cpu, ref ICacheEntry op, ref ExtensionResult extension)
        {
            int source = (int)op.ExtReg1;
            ushort value = cpu.R[source];
            if (source >= 30 && (cpu.R[SR] & 0x4000) != 0)
            {
                long accumulator = ((long)(sbyte)cpu.R[source - 14] << 32) |
                    ((long)value << 16) | cpu.R[source - 2];
                if (accumulator > int.MaxValue)
                    value = 0x7FFF;
                if (accumulator < int.MinValue)
                    value = 0x8000;
            }
            int writeResult = cpu.tlb.TLB_Write_DSP(cpu.R[0], value);
            if (writeResult != 0)
                return writeResult;
            int readResult = cpu.tlb.TLB_Read_DSP(cpu.R[3], false, out ushort loaded);
            if (readResult != 0)
                return readResult;
            extension.Writes[0] = (op.ExtReg0 << 16) | loaded;
            {
                int register = 0;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                uint next = address + 1;
                if ((address ^ next) >= ((wrap | 1) << 1) + 1)
                    next -= wrap + 1;
                extension.Writes[1] = ((uint)register << 16) | (ushort)next;
            }
            {
                int register = 3;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                uint next = address + 1;
                if ((address ^ next) >= ((wrap | 1) << 1) + 1)
                    next -= wrap + 1;
                extension.Writes[2] = ((uint)register << 16) | (ushort)next;
            }
            extension.Count = 3;
            return 0;
        }

        private static int _EXT_LSN(DSP cpu, ref ICacheEntry op, ref ExtensionResult extension)
        {
            int source = (int)op.ExtReg1;
            ushort value = cpu.R[source];
            if (source >= 30 && (cpu.R[SR] & 0x4000) != 0)
            {
                long accumulator = ((long)(sbyte)cpu.R[source - 14] << 32) |
                    ((long)value << 16) | cpu.R[source - 2];
                if (accumulator > int.MaxValue)
                    value = 0x7FFF;
                if (accumulator < int.MinValue)
                    value = 0x8000;
            }
            int writeResult = cpu.tlb.TLB_Write_DSP(cpu.R[3], value);
            if (writeResult != 0)
                return writeResult;
            int readResult = cpu.tlb.TLB_Read_DSP(cpu.R[0], false, out ushort loaded);
            if (readResult != 0)
                return readResult;
            extension.Writes[0] = (op.ExtReg0 << 16) | loaded;
            {
                int register = 0;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                int step = (short)cpu.R[register + 4];
                uint next = unchecked(address + (uint)step);
                uint boundary = (address ^ next ^ (uint)step) & ((wrap | 1) << 1);
                if (step >= 0)
                {
                    if (boundary >= wrap + 1)
                        next -= wrap + 1;
                }
                else if ((((next + wrap + 1) ^ next) & boundary) < wrap + 1)
                    next += wrap + 1;
                extension.Writes[1] = ((uint)register << 16) | (ushort)next;
            }
            {
                int register = 3;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                uint next = address + 1;
                if ((address ^ next) >= ((wrap | 1) << 1) + 1)
                    next -= wrap + 1;
                extension.Writes[2] = ((uint)register << 16) | (ushort)next;
            }
            extension.Count = 3;
            return 0;
        }

        private static int _EXT_SLN(DSP cpu, ref ICacheEntry op, ref ExtensionResult extension)
        {
            int source = (int)op.ExtReg1;
            ushort value = cpu.R[source];
            if (source >= 30 && (cpu.R[SR] & 0x4000) != 0)
            {
                long accumulator = ((long)(sbyte)cpu.R[source - 14] << 32) |
                    ((long)value << 16) | cpu.R[source - 2];
                if (accumulator > int.MaxValue)
                    value = 0x7FFF;
                if (accumulator < int.MinValue)
                    value = 0x8000;
            }
            int writeResult = cpu.tlb.TLB_Write_DSP(cpu.R[0], value);
            if (writeResult != 0)
                return writeResult;
            int readResult = cpu.tlb.TLB_Read_DSP(cpu.R[3], false, out ushort loaded);
            if (readResult != 0)
                return readResult;
            extension.Writes[0] = (op.ExtReg0 << 16) | loaded;
            {
                int register = 0;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                int step = (short)cpu.R[register + 4];
                uint next = unchecked(address + (uint)step);
                uint boundary = (address ^ next ^ (uint)step) & ((wrap | 1) << 1);
                if (step >= 0)
                {
                    if (boundary >= wrap + 1)
                        next -= wrap + 1;
                }
                else if ((((next + wrap + 1) ^ next) & boundary) < wrap + 1)
                    next += wrap + 1;
                extension.Writes[1] = ((uint)register << 16) | (ushort)next;
            }
            {
                int register = 3;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                uint next = address + 1;
                if ((address ^ next) >= ((wrap | 1) << 1) + 1)
                    next -= wrap + 1;
                extension.Writes[2] = ((uint)register << 16) | (ushort)next;
            }
            extension.Count = 3;
            return 0;
        }

        private static int _EXT_LSM(DSP cpu, ref ICacheEntry op, ref ExtensionResult extension)
        {
            int source = (int)op.ExtReg1;
            ushort value = cpu.R[source];
            if (source >= 30 && (cpu.R[SR] & 0x4000) != 0)
            {
                long accumulator = ((long)(sbyte)cpu.R[source - 14] << 32) |
                    ((long)value << 16) | cpu.R[source - 2];
                if (accumulator > int.MaxValue)
                    value = 0x7FFF;
                if (accumulator < int.MinValue)
                    value = 0x8000;
            }
            int writeResult = cpu.tlb.TLB_Write_DSP(cpu.R[3], value);
            if (writeResult != 0)
                return writeResult;
            int readResult = cpu.tlb.TLB_Read_DSP(cpu.R[0], false, out ushort loaded);
            if (readResult != 0)
                return readResult;
            extension.Writes[0] = (op.ExtReg0 << 16) | loaded;
            {
                int register = 0;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                uint next = address + 1;
                if ((address ^ next) >= ((wrap | 1) << 1) + 1)
                    next -= wrap + 1;
                extension.Writes[1] = ((uint)register << 16) | (ushort)next;
            }
            {
                int register = 3;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                int step = (short)cpu.R[register + 4];
                uint next = unchecked(address + (uint)step);
                uint boundary = (address ^ next ^ (uint)step) & ((wrap | 1) << 1);
                if (step >= 0)
                {
                    if (boundary >= wrap + 1)
                        next -= wrap + 1;
                }
                else if ((((next + wrap + 1) ^ next) & boundary) < wrap + 1)
                    next += wrap + 1;
                extension.Writes[2] = ((uint)register << 16) | (ushort)next;
            }
            extension.Count = 3;
            return 0;
        }

        private static int _EXT_SLM(DSP cpu, ref ICacheEntry op, ref ExtensionResult extension)
        {
            int source = (int)op.ExtReg1;
            ushort value = cpu.R[source];
            if (source >= 30 && (cpu.R[SR] & 0x4000) != 0)
            {
                long accumulator = ((long)(sbyte)cpu.R[source - 14] << 32) |
                    ((long)value << 16) | cpu.R[source - 2];
                if (accumulator > int.MaxValue)
                    value = 0x7FFF;
                if (accumulator < int.MinValue)
                    value = 0x8000;
            }
            int writeResult = cpu.tlb.TLB_Write_DSP(cpu.R[0], value);
            if (writeResult != 0)
                return writeResult;
            int readResult = cpu.tlb.TLB_Read_DSP(cpu.R[3], false, out ushort loaded);
            if (readResult != 0)
                return readResult;
            extension.Writes[0] = (op.ExtReg0 << 16) | loaded;
            {
                int register = 0;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                uint next = address + 1;
                if ((address ^ next) >= ((wrap | 1) << 1) + 1)
                    next -= wrap + 1;
                extension.Writes[1] = ((uint)register << 16) | (ushort)next;
            }
            {
                int register = 3;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                int step = (short)cpu.R[register + 4];
                uint next = unchecked(address + (uint)step);
                uint boundary = (address ^ next ^ (uint)step) & ((wrap | 1) << 1);
                if (step >= 0)
                {
                    if (boundary >= wrap + 1)
                        next -= wrap + 1;
                }
                else if ((((next + wrap + 1) ^ next) & boundary) < wrap + 1)
                    next += wrap + 1;
                extension.Writes[2] = ((uint)register << 16) | (ushort)next;
            }
            extension.Count = 3;
            return 0;
        }

        private static int _EXT_LSNM(DSP cpu, ref ICacheEntry op, ref ExtensionResult extension)
        {
            int source = (int)op.ExtReg1;
            ushort value = cpu.R[source];
            if (source >= 30 && (cpu.R[SR] & 0x4000) != 0)
            {
                long accumulator = ((long)(sbyte)cpu.R[source - 14] << 32) |
                    ((long)value << 16) | cpu.R[source - 2];
                if (accumulator > int.MaxValue)
                    value = 0x7FFF;
                if (accumulator < int.MinValue)
                    value = 0x8000;
            }
            int writeResult = cpu.tlb.TLB_Write_DSP(cpu.R[3], value);
            if (writeResult != 0)
                return writeResult;
            int readResult = cpu.tlb.TLB_Read_DSP(cpu.R[0], false, out ushort loaded);
            if (readResult != 0)
                return readResult;
            extension.Writes[0] = (op.ExtReg0 << 16) | loaded;
            {
                int register = 0;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                int step = (short)cpu.R[register + 4];
                uint next = unchecked(address + (uint)step);
                uint boundary = (address ^ next ^ (uint)step) & ((wrap | 1) << 1);
                if (step >= 0)
                {
                    if (boundary >= wrap + 1)
                        next -= wrap + 1;
                }
                else if ((((next + wrap + 1) ^ next) & boundary) < wrap + 1)
                    next += wrap + 1;
                extension.Writes[1] = ((uint)register << 16) | (ushort)next;
            }
            {
                int register = 3;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                int step = (short)cpu.R[register + 4];
                uint next = unchecked(address + (uint)step);
                uint boundary = (address ^ next ^ (uint)step) & ((wrap | 1) << 1);
                if (step >= 0)
                {
                    if (boundary >= wrap + 1)
                        next -= wrap + 1;
                }
                else if ((((next + wrap + 1) ^ next) & boundary) < wrap + 1)
                    next += wrap + 1;
                extension.Writes[2] = ((uint)register << 16) | (ushort)next;
            }
            extension.Count = 3;
            return 0;
        }

        private static int _EXT_SLNM(DSP cpu, ref ICacheEntry op, ref ExtensionResult extension)
        {
            int source = (int)op.ExtReg1;
            ushort value = cpu.R[source];
            if (source >= 30 && (cpu.R[SR] & 0x4000) != 0)
            {
                long accumulator = ((long)(sbyte)cpu.R[source - 14] << 32) |
                    ((long)value << 16) | cpu.R[source - 2];
                if (accumulator > int.MaxValue)
                    value = 0x7FFF;
                if (accumulator < int.MinValue)
                    value = 0x8000;
            }
            int writeResult = cpu.tlb.TLB_Write_DSP(cpu.R[0], value);
            if (writeResult != 0)
                return writeResult;
            int readResult = cpu.tlb.TLB_Read_DSP(cpu.R[3], false, out ushort loaded);
            if (readResult != 0)
                return readResult;
            extension.Writes[0] = (op.ExtReg0 << 16) | loaded;
            {
                int register = 0;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                int step = (short)cpu.R[register + 4];
                uint next = unchecked(address + (uint)step);
                uint boundary = (address ^ next ^ (uint)step) & ((wrap | 1) << 1);
                if (step >= 0)
                {
                    if (boundary >= wrap + 1)
                        next -= wrap + 1;
                }
                else if ((((next + wrap + 1) ^ next) & boundary) < wrap + 1)
                    next += wrap + 1;
                extension.Writes[1] = ((uint)register << 16) | (ushort)next;
            }
            {
                int register = 3;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                int step = (short)cpu.R[register + 4];
                uint next = unchecked(address + (uint)step);
                uint boundary = (address ^ next ^ (uint)step) & ((wrap | 1) << 1);
                if (step >= 0)
                {
                    if (boundary >= wrap + 1)
                        next -= wrap + 1;
                }
                else if ((((next + wrap + 1) ^ next) & boundary) < wrap + 1)
                    next += wrap + 1;
                extension.Writes[2] = ((uint)register << 16) | (ushort)next;
            }
            extension.Count = 3;
            return 0;
        }

        private static int _EXT_LDAX(DSP cpu, ref ICacheEntry op, ref ExtensionResult extension)
        {
            ushort firstAddress = cpu.R[op.ExtReg2];
            ushort secondAddress = cpu.R[3];
            int firstResult = cpu.tlb.TLB_Read_DSP(firstAddress, false, out ushort first);
            if (firstResult != 0)
                return firstResult;
            ushort second = first;
            // The second bus receives the first bus value when both addresses
            // select the same 1K-word memory area.
            if ((firstAddress >> 10) != (secondAddress >> 10))
            {
                int secondResult = cpu.tlb.TLB_Read_DSP(secondAddress, false, out second);
                if (secondResult != 0)
                    return secondResult;
            }
            extension.Writes[0] = (op.ExtReg0 << 16) | first;
            extension.Writes[1] = (op.ExtReg1 << 16) | second;
            {
                int register = (int)op.ExtReg2;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                uint next = address + 1;
                if ((address ^ next) >= ((wrap | 1) << 1) + 1)
                    next -= wrap + 1;
                extension.Writes[2] = ((uint)register << 16) | (ushort)next;
            }
            {
                int register = 3;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                uint next = address + 1;
                if ((address ^ next) >= ((wrap | 1) << 1) + 1)
                    next -= wrap + 1;
                extension.Writes[3] = ((uint)register << 16) | (ushort)next;
            }
            extension.Count = 4;
            return 0;
        }

        private static int _EXT_LDAXN(DSP cpu, ref ICacheEntry op, ref ExtensionResult extension)
        {
            ushort firstAddress = cpu.R[op.ExtReg2];
            ushort secondAddress = cpu.R[3];
            int firstResult = cpu.tlb.TLB_Read_DSP(firstAddress, false, out ushort first);
            if (firstResult != 0)
                return firstResult;
            ushort second = first;
            // The second bus receives the first bus value when both addresses
            // select the same 1K-word memory area.
            if ((firstAddress >> 10) != (secondAddress >> 10))
            {
                int secondResult = cpu.tlb.TLB_Read_DSP(secondAddress, false, out second);
                if (secondResult != 0)
                    return secondResult;
            }
            extension.Writes[0] = (op.ExtReg0 << 16) | first;
            extension.Writes[1] = (op.ExtReg1 << 16) | second;
            {
                int register = (int)op.ExtReg2;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                int step = (short)cpu.R[register + 4];
                uint next = unchecked(address + (uint)step);
                uint boundary = (address ^ next ^ (uint)step) & ((wrap | 1) << 1);
                if (step >= 0)
                {
                    if (boundary >= wrap + 1)
                        next -= wrap + 1;
                }
                else if ((((next + wrap + 1) ^ next) & boundary) < wrap + 1)
                    next += wrap + 1;
                extension.Writes[2] = ((uint)register << 16) | (ushort)next;
            }
            {
                int register = 3;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                uint next = address + 1;
                if ((address ^ next) >= ((wrap | 1) << 1) + 1)
                    next -= wrap + 1;
                extension.Writes[3] = ((uint)register << 16) | (ushort)next;
            }
            extension.Count = 4;
            return 0;
        }

        private static int _EXT_LDAXM(DSP cpu, ref ICacheEntry op, ref ExtensionResult extension)
        {
            ushort firstAddress = cpu.R[op.ExtReg2];
            ushort secondAddress = cpu.R[3];
            int firstResult = cpu.tlb.TLB_Read_DSP(firstAddress, false, out ushort first);
            if (firstResult != 0)
                return firstResult;
            ushort second = first;
            // The second bus receives the first bus value when both addresses
            // select the same 1K-word memory area.
            if ((firstAddress >> 10) != (secondAddress >> 10))
            {
                int secondResult = cpu.tlb.TLB_Read_DSP(secondAddress, false, out second);
                if (secondResult != 0)
                    return secondResult;
            }
            extension.Writes[0] = (op.ExtReg0 << 16) | first;
            extension.Writes[1] = (op.ExtReg1 << 16) | second;
            {
                int register = (int)op.ExtReg2;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                uint next = address + 1;
                if ((address ^ next) >= ((wrap | 1) << 1) + 1)
                    next -= wrap + 1;
                extension.Writes[2] = ((uint)register << 16) | (ushort)next;
            }
            {
                int register = 3;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                int step = (short)cpu.R[register + 4];
                uint next = unchecked(address + (uint)step);
                uint boundary = (address ^ next ^ (uint)step) & ((wrap | 1) << 1);
                if (step >= 0)
                {
                    if (boundary >= wrap + 1)
                        next -= wrap + 1;
                }
                else if ((((next + wrap + 1) ^ next) & boundary) < wrap + 1)
                    next += wrap + 1;
                extension.Writes[3] = ((uint)register << 16) | (ushort)next;
            }
            extension.Count = 4;
            return 0;
        }

        private static int _EXT_LDAXNM(DSP cpu, ref ICacheEntry op, ref ExtensionResult extension)
        {
            ushort firstAddress = cpu.R[op.ExtReg2];
            ushort secondAddress = cpu.R[3];
            int firstResult = cpu.tlb.TLB_Read_DSP(firstAddress, false, out ushort first);
            if (firstResult != 0)
                return firstResult;
            ushort second = first;
            // The second bus receives the first bus value when both addresses
            // select the same 1K-word memory area.
            if ((firstAddress >> 10) != (secondAddress >> 10))
            {
                int secondResult = cpu.tlb.TLB_Read_DSP(secondAddress, false, out second);
                if (secondResult != 0)
                    return secondResult;
            }
            extension.Writes[0] = (op.ExtReg0 << 16) | first;
            extension.Writes[1] = (op.ExtReg1 << 16) | second;
            {
                int register = (int)op.ExtReg2;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                int step = (short)cpu.R[register + 4];
                uint next = unchecked(address + (uint)step);
                uint boundary = (address ^ next ^ (uint)step) & ((wrap | 1) << 1);
                if (step >= 0)
                {
                    if (boundary >= wrap + 1)
                        next -= wrap + 1;
                }
                else if ((((next + wrap + 1) ^ next) & boundary) < wrap + 1)
                    next += wrap + 1;
                extension.Writes[2] = ((uint)register << 16) | (ushort)next;
            }
            {
                int register = 3;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                int step = (short)cpu.R[register + 4];
                uint next = unchecked(address + (uint)step);
                uint boundary = (address ^ next ^ (uint)step) & ((wrap | 1) << 1);
                if (step >= 0)
                {
                    if (boundary >= wrap + 1)
                        next -= wrap + 1;
                }
                else if ((((next + wrap + 1) ^ next) & boundary) < wrap + 1)
                    next += wrap + 1;
                extension.Writes[3] = ((uint)register << 16) | (ushort)next;
            }
            extension.Count = 4;
            return 0;
        }

        private static int _EXT_LD(DSP cpu, ref ICacheEntry op, ref ExtensionResult extension)
        {
            ushort firstAddress = cpu.R[op.ExtReg2];
            ushort secondAddress = cpu.R[3];
            int firstResult = cpu.tlb.TLB_Read_DSP(firstAddress, false, out ushort first);
            if (firstResult != 0)
                return firstResult;
            ushort second = first;
            // The second bus receives the first bus value when both addresses
            // select the same 1K-word memory area.
            if ((firstAddress >> 10) != (secondAddress >> 10))
            {
                int secondResult = cpu.tlb.TLB_Read_DSP(secondAddress, false, out second);
                if (secondResult != 0)
                    return secondResult;
            }
            extension.Writes[0] = (op.ExtReg0 << 16) | first;
            extension.Writes[1] = (op.ExtReg1 << 16) | second;
            {
                int register = (int)op.ExtReg2;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                uint next = address + 1;
                if ((address ^ next) >= ((wrap | 1) << 1) + 1)
                    next -= wrap + 1;
                extension.Writes[2] = ((uint)register << 16) | (ushort)next;
            }
            {
                int register = 3;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                uint next = address + 1;
                if ((address ^ next) >= ((wrap | 1) << 1) + 1)
                    next -= wrap + 1;
                extension.Writes[3] = ((uint)register << 16) | (ushort)next;
            }
            extension.Count = 4;
            return 0;
        }

        private static int _EXT_LDN(DSP cpu, ref ICacheEntry op, ref ExtensionResult extension)
        {
            ushort firstAddress = cpu.R[op.ExtReg2];
            ushort secondAddress = cpu.R[3];
            int firstResult = cpu.tlb.TLB_Read_DSP(firstAddress, false, out ushort first);
            if (firstResult != 0)
                return firstResult;
            ushort second = first;
            // The second bus receives the first bus value when both addresses
            // select the same 1K-word memory area.
            if ((firstAddress >> 10) != (secondAddress >> 10))
            {
                int secondResult = cpu.tlb.TLB_Read_DSP(secondAddress, false, out second);
                if (secondResult != 0)
                    return secondResult;
            }
            extension.Writes[0] = (op.ExtReg0 << 16) | first;
            extension.Writes[1] = (op.ExtReg1 << 16) | second;
            {
                int register = (int)op.ExtReg2;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                int step = (short)cpu.R[register + 4];
                uint next = unchecked(address + (uint)step);
                uint boundary = (address ^ next ^ (uint)step) & ((wrap | 1) << 1);
                if (step >= 0)
                {
                    if (boundary >= wrap + 1)
                        next -= wrap + 1;
                }
                else if ((((next + wrap + 1) ^ next) & boundary) < wrap + 1)
                    next += wrap + 1;
                extension.Writes[2] = ((uint)register << 16) | (ushort)next;
            }
            {
                int register = 3;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                uint next = address + 1;
                if ((address ^ next) >= ((wrap | 1) << 1) + 1)
                    next -= wrap + 1;
                extension.Writes[3] = ((uint)register << 16) | (ushort)next;
            }
            extension.Count = 4;
            return 0;
        }

        private static int _EXT_LDM(DSP cpu, ref ICacheEntry op, ref ExtensionResult extension)
        {
            ushort firstAddress = cpu.R[op.ExtReg2];
            ushort secondAddress = cpu.R[3];
            int firstResult = cpu.tlb.TLB_Read_DSP(firstAddress, false, out ushort first);
            if (firstResult != 0)
                return firstResult;
            ushort second = first;
            // The second bus receives the first bus value when both addresses
            // select the same 1K-word memory area.
            if ((firstAddress >> 10) != (secondAddress >> 10))
            {
                int secondResult = cpu.tlb.TLB_Read_DSP(secondAddress, false, out second);
                if (secondResult != 0)
                    return secondResult;
            }
            extension.Writes[0] = (op.ExtReg0 << 16) | first;
            extension.Writes[1] = (op.ExtReg1 << 16) | second;
            {
                int register = (int)op.ExtReg2;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                uint next = address + 1;
                if ((address ^ next) >= ((wrap | 1) << 1) + 1)
                    next -= wrap + 1;
                extension.Writes[2] = ((uint)register << 16) | (ushort)next;
            }
            {
                int register = 3;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                int step = (short)cpu.R[register + 4];
                uint next = unchecked(address + (uint)step);
                uint boundary = (address ^ next ^ (uint)step) & ((wrap | 1) << 1);
                if (step >= 0)
                {
                    if (boundary >= wrap + 1)
                        next -= wrap + 1;
                }
                else if ((((next + wrap + 1) ^ next) & boundary) < wrap + 1)
                    next += wrap + 1;
                extension.Writes[3] = ((uint)register << 16) | (ushort)next;
            }
            extension.Count = 4;
            return 0;
        }

        private static int _EXT_LDNM(DSP cpu, ref ICacheEntry op, ref ExtensionResult extension)
        {
            ushort firstAddress = cpu.R[op.ExtReg2];
            ushort secondAddress = cpu.R[3];
            int firstResult = cpu.tlb.TLB_Read_DSP(firstAddress, false, out ushort first);
            if (firstResult != 0)
                return firstResult;
            ushort second = first;
            // The second bus receives the first bus value when both addresses
            // select the same 1K-word memory area.
            if ((firstAddress >> 10) != (secondAddress >> 10))
            {
                int secondResult = cpu.tlb.TLB_Read_DSP(secondAddress, false, out second);
                if (secondResult != 0)
                    return secondResult;
            }
            extension.Writes[0] = (op.ExtReg0 << 16) | first;
            extension.Writes[1] = (op.ExtReg1 << 16) | second;
            {
                int register = (int)op.ExtReg2;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                int step = (short)cpu.R[register + 4];
                uint next = unchecked(address + (uint)step);
                uint boundary = (address ^ next ^ (uint)step) & ((wrap | 1) << 1);
                if (step >= 0)
                {
                    if (boundary >= wrap + 1)
                        next -= wrap + 1;
                }
                else if ((((next + wrap + 1) ^ next) & boundary) < wrap + 1)
                    next += wrap + 1;
                extension.Writes[2] = ((uint)register << 16) | (ushort)next;
            }
            {
                int register = 3;
                uint address = cpu.R[register];
                uint wrap = cpu.R[register + 8];
                int step = (short)cpu.R[register + 4];
                uint next = unchecked(address + (uint)step);
                uint boundary = (address ^ next ^ (uint)step) & ((wrap | 1) << 1);
                if (step >= 0)
                {
                    if (boundary >= wrap + 1)
                        next -= wrap + 1;
                }
                else if ((((next + wrap + 1) ^ next) & boundary) < wrap + 1)
                    next += wrap + 1;
                extension.Writes[3] = ((uint)register << 16) | (ushort)next;
            }
            extension.Count = 4;
            return 0;
        }

        private static int _ASM_NOP(DSP cpu, ref ICacheEntry op)
        {

            return 0;
        }

        private static int _ASM_NX(DSP cpu, ref ICacheEntry op)
        {

            return 0;
        }

        private static int _ASM_HALT(DSP cpu, ref ICacheEntry op)
        {
            RAM.HW_REGS[HWController.DSPInterface.CONTROL] |= 4;
            cpu.BranchTaken = true;
            return 0;
        }

        private static int _ASM_LRI(DSP cpu, ref ICacheEntry op)
        {
            ushort value = op.Immediate;
            int destination = (int)op.Reg0;
            switch (destination)
            {
                case 12: case 13: case 14: case 15:
                {
                    int stack = destination - 12;
                    if (RAM.DSP_STACK_DEPTH[stack] == (stack == 0 ? 8 : 4))
                    {
                        cpu.LastError = "DSP stack overflow.";
                        return StackFault;
                    }
                    RAM.DSP_STACKS[stack * 8 + RAM.DSP_STACK_DEPTH[stack]++] = cpu.R[destination];
                    break;
                }
                case 16: case 17:
                    value = unchecked((ushort)(sbyte)value);
                    break;
                case 18: case 22:
                    value &= 0xFF;
                    break;
                case 19:
                    value &= 0xFEFF;
                    break;
                case 30: case 31:
                    if ((cpu.R[SR] & 0x4000) != 0)
                    {
                        cpu.R[destination - 2] = 0;
                        cpu.R[destination - 14] = (ushort)((short)value < 0 ? 0xFFFF : 0);
                    }
                    break;
            }
            cpu.R[destination] = value;
            return 0;
        }

        private static int _ASM_LRIS(DSP cpu, ref ICacheEntry op)
        {
            ushort value = op.Immediate;
            int destination = (int)op.Reg0;
            switch (destination)
            {
                case 12: case 13: case 14: case 15:
                {
                    int stack = destination - 12;
                    if (RAM.DSP_STACK_DEPTH[stack] == (stack == 0 ? 8 : 4))
                    {
                        cpu.LastError = "DSP stack overflow.";
                        return StackFault;
                    }
                    RAM.DSP_STACKS[stack * 8 + RAM.DSP_STACK_DEPTH[stack]++] = cpu.R[destination];
                    break;
                }
                case 16: case 17:
                    value = unchecked((ushort)(sbyte)value);
                    break;
                case 18: case 22:
                    value &= 0xFF;
                    break;
                case 19:
                    value &= 0xFEFF;
                    break;
                case 30: case 31:
                    if ((cpu.R[SR] & 0x4000) != 0)
                    {
                        cpu.R[destination - 2] = 0;
                        cpu.R[destination - 14] = (ushort)((short)value < 0 ? 0xFFFF : 0);
                    }
                    break;
            }
            cpu.R[destination] = value;
            return 0;
        }

        private static int _ASM_MRR(DSP cpu, ref ICacheEntry op)
        {
            int source = (int)op.Reg1;
            ushort value = cpu.R[source];
            switch (source)
            {
                case 12: case 13: case 14: case 15:
                {
                    int stack = source - 12;
                    if (RAM.DSP_STACK_DEPTH[stack] == 0)
                    {
                        cpu.LastError = "DSP stack underflow.";
                        return StackFault;
                    }
                    value = cpu.R[source];
                    cpu.R[source] = RAM.DSP_STACKS[stack * 8 + --RAM.DSP_STACK_DEPTH[stack]];
                    break;
                }
                case 16: case 17:
                    value = unchecked((ushort)(sbyte)value);
                    break;
                case 18: case 22:
                    value &= 0xFF;
                    break;
                case 19:
                    value &= 0xFEFF;
                    break;
                case 30: case 31:
                    if ((cpu.R[SR] & 0x4000) != 0)
                    {
                        int accumulator = source - 30;
                        long full = ((long)(sbyte)cpu.R[16 + accumulator] << 32) |
                            ((long)cpu.R[source] << 16) | cpu.R[28 + accumulator];
                        if (full > int.MaxValue)
                            value = 0x7FFF;
                        if (full < int.MinValue)
                            value = 0x8000;
                    }
                    break;
            }
            int destination = (int)op.Reg0;
            switch (destination)
            {
                case 12: case 13: case 14: case 15:
                {
                    int stack = destination - 12;
                    if (RAM.DSP_STACK_DEPTH[stack] == (stack == 0 ? 8 : 4))
                    {
                        cpu.LastError = "DSP stack overflow.";
                        return StackFault;
                    }
                    RAM.DSP_STACKS[stack * 8 + RAM.DSP_STACK_DEPTH[stack]++] = cpu.R[destination];
                    break;
                }
                case 16: case 17:
                    value = unchecked((ushort)(sbyte)value);
                    break;
                case 18: case 22:
                    value &= 0xFF;
                    break;
                case 19:
                    value &= 0xFEFF;
                    break;
                case 30: case 31:
                    if ((cpu.R[SR] & 0x4000) != 0)
                    {
                        cpu.R[destination - 2] = 0;
                        cpu.R[destination - 14] = (ushort)((short)value < 0 ? 0xFFFF : 0);
                    }
                    break;
            }
            cpu.R[destination] = value;
            return 0;
        }

        private static int _ASM_LR(DSP cpu, ref ICacheEntry op)
        {
            int result = cpu.tlb.TLB_Read_DSP(op.Immediate, false, out ushort value);
            if (result != 0)
                return result;
            int destination = (int)op.Reg0;
            switch (destination)
            {
                case 12: case 13: case 14: case 15:
                {
                    int stack = destination - 12;
                    if (RAM.DSP_STACK_DEPTH[stack] == (stack == 0 ? 8 : 4))
                    {
                        cpu.LastError = "DSP stack overflow.";
                        return StackFault;
                    }
                    RAM.DSP_STACKS[stack * 8 + RAM.DSP_STACK_DEPTH[stack]++] = cpu.R[destination];
                    break;
                }
                case 16: case 17:
                    value = unchecked((ushort)(sbyte)value);
                    break;
                case 18: case 22:
                    value &= 0xFF;
                    break;
                case 19:
                    value &= 0xFEFF;
                    break;
                case 30: case 31:
                    if ((cpu.R[SR] & 0x4000) != 0)
                    {
                        cpu.R[destination - 2] = 0;
                        cpu.R[destination - 14] = (ushort)((short)value < 0 ? 0xFFFF : 0);
                    }
                    break;
            }
            cpu.R[destination] = value;
            return 0;
        }

        private static int _ASM_LRS(DSP cpu, ref ICacheEntry op)
        {
            int result = cpu.tlb.TLB_Read_DSP((ushort)((cpu.R[CR] << 8) | op.Immediate), false, out ushort value);
            if (result != 0)
                return result;
            int destination = (int)op.Reg0;
            switch (destination)
            {
                case 12: case 13: case 14: case 15:
                {
                    int stack = destination - 12;
                    if (RAM.DSP_STACK_DEPTH[stack] == (stack == 0 ? 8 : 4))
                    {
                        cpu.LastError = "DSP stack overflow.";
                        return StackFault;
                    }
                    RAM.DSP_STACKS[stack * 8 + RAM.DSP_STACK_DEPTH[stack]++] = cpu.R[destination];
                    break;
                }
                case 16: case 17:
                    value = unchecked((ushort)(sbyte)value);
                    break;
                case 18: case 22:
                    value &= 0xFF;
                    break;
                case 19:
                    value &= 0xFEFF;
                    break;
                case 30: case 31:
                    if ((cpu.R[SR] & 0x4000) != 0)
                    {
                        cpu.R[destination - 2] = 0;
                        cpu.R[destination - 14] = (ushort)((short)value < 0 ? 0xFFFF : 0);
                    }
                    break;
            }
            cpu.R[destination] = value;
            return 0;
        }

        private static int _ASM_LRR(DSP cpu, ref ICacheEntry op)
        {
            int result = cpu.tlb.TLB_Read_DSP(cpu.R[op.Reg2], false, out ushort value);
            if (result != 0)
                return result;
            int destination = (int)op.Reg0;
            switch (destination)
            {
                case 12: case 13: case 14: case 15:
                {
                    int stack = destination - 12;
                    if (RAM.DSP_STACK_DEPTH[stack] == (stack == 0 ? 8 : 4))
                    {
                        cpu.LastError = "DSP stack overflow.";
                        return StackFault;
                    }
                    RAM.DSP_STACKS[stack * 8 + RAM.DSP_STACK_DEPTH[stack]++] = cpu.R[destination];
                    break;
                }
                case 16: case 17:
                    value = unchecked((ushort)(sbyte)value);
                    break;
                case 18: case 22:
                    value &= 0xFF;
                    break;
                case 19:
                    value &= 0xFEFF;
                    break;
                case 30: case 31:
                    if ((cpu.R[SR] & 0x4000) != 0)
                    {
                        cpu.R[destination - 2] = 0;
                        cpu.R[destination - 14] = (ushort)((short)value < 0 ? 0xFFFF : 0);
                    }
                    break;
            }
            cpu.R[destination] = value;
            return 0;
        }

        private static int _ASM_LRRD(DSP cpu, ref ICacheEntry op)
        {
            int result = cpu.tlb.TLB_Read_DSP(cpu.R[op.Reg2], false, out ushort value);
            if (result != 0)
                return result;
            int destination = (int)op.Reg0;
            switch (destination)
            {
                case 12: case 13: case 14: case 15:
                {
                    int stack = destination - 12;
                    if (RAM.DSP_STACK_DEPTH[stack] == (stack == 0 ? 8 : 4))
                    {
                        cpu.LastError = "DSP stack overflow.";
                        return StackFault;
                    }
                    RAM.DSP_STACKS[stack * 8 + RAM.DSP_STACK_DEPTH[stack]++] = cpu.R[destination];
                    break;
                }
                case 16: case 17:
                    value = unchecked((ushort)(sbyte)value);
                    break;
                case 18: case 22:
                    value &= 0xFF;
                    break;
                case 19:
                    value &= 0xFEFF;
                    break;
                case 30: case 31:
                    if ((cpu.R[SR] & 0x4000) != 0)
                    {
                        cpu.R[destination - 2] = 0;
                        cpu.R[destination - 14] = (ushort)((short)value < 0 ? 0xFFFF : 0);
                    }
                    break;
            }
            cpu.R[destination] = value;
            int ar = (int)op.Reg2;
            uint address = cpu.R[ar];
            uint wrap = cpu.R[ar + 8];
            uint next = address + wrap;
            uint boundary = (address ^ next) & ((wrap | 1) << 1);
            if (boundary >= wrap + 1)
                next -= wrap + 1;
            cpu.R[ar] = (ushort)next;
            return 0;
        }

        private static int _ASM_LRRI(DSP cpu, ref ICacheEntry op)
        {
            int result = cpu.tlb.TLB_Read_DSP(cpu.R[op.Reg2], false, out ushort value);
            if (result != 0)
                return result;
            int destination = (int)op.Reg0;
            switch (destination)
            {
                case 12: case 13: case 14: case 15:
                {
                    int stack = destination - 12;
                    if (RAM.DSP_STACK_DEPTH[stack] == (stack == 0 ? 8 : 4))
                    {
                        cpu.LastError = "DSP stack overflow.";
                        return StackFault;
                    }
                    RAM.DSP_STACKS[stack * 8 + RAM.DSP_STACK_DEPTH[stack]++] = cpu.R[destination];
                    break;
                }
                case 16: case 17:
                    value = unchecked((ushort)(sbyte)value);
                    break;
                case 18: case 22:
                    value &= 0xFF;
                    break;
                case 19:
                    value &= 0xFEFF;
                    break;
                case 30: case 31:
                    if ((cpu.R[SR] & 0x4000) != 0)
                    {
                        cpu.R[destination - 2] = 0;
                        cpu.R[destination - 14] = (ushort)((short)value < 0 ? 0xFFFF : 0);
                    }
                    break;
            }
            cpu.R[destination] = value;
            int ar = (int)op.Reg2;
            uint address = cpu.R[ar];
            uint wrap = cpu.R[ar + 8];
            uint next = address + 1;
            if ((address ^ next) >= ((wrap | 1) << 1) + 1)
                next -= wrap + 1;
            cpu.R[ar] = (ushort)next;
            return 0;
        }

        private static int _ASM_LRRN(DSP cpu, ref ICacheEntry op)
        {
            int result = cpu.tlb.TLB_Read_DSP(cpu.R[op.Reg2], false, out ushort value);
            if (result != 0)
                return result;
            int destination = (int)op.Reg0;
            switch (destination)
            {
                case 12: case 13: case 14: case 15:
                {
                    int stack = destination - 12;
                    if (RAM.DSP_STACK_DEPTH[stack] == (stack == 0 ? 8 : 4))
                    {
                        cpu.LastError = "DSP stack overflow.";
                        return StackFault;
                    }
                    RAM.DSP_STACKS[stack * 8 + RAM.DSP_STACK_DEPTH[stack]++] = cpu.R[destination];
                    break;
                }
                case 16: case 17:
                    value = unchecked((ushort)(sbyte)value);
                    break;
                case 18: case 22:
                    value &= 0xFF;
                    break;
                case 19:
                    value &= 0xFEFF;
                    break;
                case 30: case 31:
                    if ((cpu.R[SR] & 0x4000) != 0)
                    {
                        cpu.R[destination - 2] = 0;
                        cpu.R[destination - 14] = (ushort)((short)value < 0 ? 0xFFFF : 0);
                    }
                    break;
            }
            cpu.R[destination] = value;
            int ar = (int)op.Reg2;
            uint address = cpu.R[ar];
            uint wrap = cpu.R[ar + 8];
            int step = (short)cpu.R[ar + 4];
            uint next = unchecked(address + (uint)step);
            uint boundary = (address ^ next ^ (uint)step) & ((wrap | 1) << 1);
            bool forward = step >= 0;
            if (forward)
            {
                if (boundary >= wrap + 1)
                    next -= wrap + 1;
            }
            else if ((((next + wrap + 1) ^ next) & boundary) < wrap + 1)
                next += wrap + 1;
            cpu.R[ar] = (ushort)next;
            return 0;
        }

        private static int _ASM_ILRR(DSP cpu, ref ICacheEntry op)
        {
            int result = cpu.tlb.TLB_Read_DSP(cpu.R[op.Reg2], true, out ushort value);
            if (result != 0)
                return result;
            int destination = (int)op.Reg0;
            switch (destination)
            {
                case 12: case 13: case 14: case 15:
                {
                    int stack = destination - 12;
                    if (RAM.DSP_STACK_DEPTH[stack] == (stack == 0 ? 8 : 4))
                    {
                        cpu.LastError = "DSP stack overflow.";
                        return StackFault;
                    }
                    RAM.DSP_STACKS[stack * 8 + RAM.DSP_STACK_DEPTH[stack]++] = cpu.R[destination];
                    break;
                }
                case 16: case 17:
                    value = unchecked((ushort)(sbyte)value);
                    break;
                case 18: case 22:
                    value &= 0xFF;
                    break;
                case 19:
                    value &= 0xFEFF;
                    break;
                case 30: case 31:
                    if ((cpu.R[SR] & 0x4000) != 0)
                    {
                        cpu.R[destination - 2] = 0;
                        cpu.R[destination - 14] = (ushort)((short)value < 0 ? 0xFFFF : 0);
                    }
                    break;
            }
            cpu.R[destination] = value;
            return 0;
        }

        private static int _ASM_ILRRD(DSP cpu, ref ICacheEntry op)
        {
            int result = cpu.tlb.TLB_Read_DSP(cpu.R[op.Reg2], true, out ushort value);
            if (result != 0)
                return result;
            int destination = (int)op.Reg0;
            switch (destination)
            {
                case 12: case 13: case 14: case 15:
                {
                    int stack = destination - 12;
                    if (RAM.DSP_STACK_DEPTH[stack] == (stack == 0 ? 8 : 4))
                    {
                        cpu.LastError = "DSP stack overflow.";
                        return StackFault;
                    }
                    RAM.DSP_STACKS[stack * 8 + RAM.DSP_STACK_DEPTH[stack]++] = cpu.R[destination];
                    break;
                }
                case 16: case 17:
                    value = unchecked((ushort)(sbyte)value);
                    break;
                case 18: case 22:
                    value &= 0xFF;
                    break;
                case 19:
                    value &= 0xFEFF;
                    break;
                case 30: case 31:
                    if ((cpu.R[SR] & 0x4000) != 0)
                    {
                        cpu.R[destination - 2] = 0;
                        cpu.R[destination - 14] = (ushort)((short)value < 0 ? 0xFFFF : 0);
                    }
                    break;
            }
            cpu.R[destination] = value;
            int ar = (int)op.Reg2;
            uint address = cpu.R[ar];
            uint wrap = cpu.R[ar + 8];
            uint next = address + wrap;
            uint boundary = (address ^ next) & ((wrap | 1) << 1);
            if (boundary >= wrap + 1)
                next -= wrap + 1;
            cpu.R[ar] = (ushort)next;
            return 0;
        }

        private static int _ASM_ILRRI(DSP cpu, ref ICacheEntry op)
        {
            int result = cpu.tlb.TLB_Read_DSP(cpu.R[op.Reg2], true, out ushort value);
            if (result != 0)
                return result;
            int destination = (int)op.Reg0;
            switch (destination)
            {
                case 12: case 13: case 14: case 15:
                {
                    int stack = destination - 12;
                    if (RAM.DSP_STACK_DEPTH[stack] == (stack == 0 ? 8 : 4))
                    {
                        cpu.LastError = "DSP stack overflow.";
                        return StackFault;
                    }
                    RAM.DSP_STACKS[stack * 8 + RAM.DSP_STACK_DEPTH[stack]++] = cpu.R[destination];
                    break;
                }
                case 16: case 17:
                    value = unchecked((ushort)(sbyte)value);
                    break;
                case 18: case 22:
                    value &= 0xFF;
                    break;
                case 19:
                    value &= 0xFEFF;
                    break;
                case 30: case 31:
                    if ((cpu.R[SR] & 0x4000) != 0)
                    {
                        cpu.R[destination - 2] = 0;
                        cpu.R[destination - 14] = (ushort)((short)value < 0 ? 0xFFFF : 0);
                    }
                    break;
            }
            cpu.R[destination] = value;
            int ar = (int)op.Reg2;
            uint address = cpu.R[ar];
            uint wrap = cpu.R[ar + 8];
            uint next = address + 1;
            if ((address ^ next) >= ((wrap | 1) << 1) + 1)
                next -= wrap + 1;
            cpu.R[ar] = (ushort)next;
            return 0;
        }

        private static int _ASM_ILRRN(DSP cpu, ref ICacheEntry op)
        {
            int result = cpu.tlb.TLB_Read_DSP(cpu.R[op.Reg2], true, out ushort value);
            if (result != 0)
                return result;
            int destination = (int)op.Reg0;
            switch (destination)
            {
                case 12: case 13: case 14: case 15:
                {
                    int stack = destination - 12;
                    if (RAM.DSP_STACK_DEPTH[stack] == (stack == 0 ? 8 : 4))
                    {
                        cpu.LastError = "DSP stack overflow.";
                        return StackFault;
                    }
                    RAM.DSP_STACKS[stack * 8 + RAM.DSP_STACK_DEPTH[stack]++] = cpu.R[destination];
                    break;
                }
                case 16: case 17:
                    value = unchecked((ushort)(sbyte)value);
                    break;
                case 18: case 22:
                    value &= 0xFF;
                    break;
                case 19:
                    value &= 0xFEFF;
                    break;
                case 30: case 31:
                    if ((cpu.R[SR] & 0x4000) != 0)
                    {
                        cpu.R[destination - 2] = 0;
                        cpu.R[destination - 14] = (ushort)((short)value < 0 ? 0xFFFF : 0);
                    }
                    break;
            }
            cpu.R[destination] = value;
            int ar = (int)op.Reg2;
            uint address = cpu.R[ar];
            uint wrap = cpu.R[ar + 8];
            int step = (short)cpu.R[ar + 4];
            uint next = unchecked(address + (uint)step);
            uint boundary = (address ^ next ^ (uint)step) & ((wrap | 1) << 1);
            bool forward = step >= 0;
            if (forward)
            {
                if (boundary >= wrap + 1)
                    next -= wrap + 1;
            }
            else if ((((next + wrap + 1) ^ next) & boundary) < wrap + 1)
                next += wrap + 1;
            cpu.R[ar] = (ushort)next;
            return 0;
        }

        private static int _ASM_SR(DSP cpu, ref ICacheEntry op)
        {
            int source = (int)op.Reg0;
            ushort value = cpu.R[source];
            switch (source)
            {
                case 12: case 13: case 14: case 15:
                {
                    int stack = source - 12;
                    if (RAM.DSP_STACK_DEPTH[stack] == 0)
                    {
                        cpu.LastError = "DSP stack underflow.";
                        return StackFault;
                    }
                    value = cpu.R[source];
                    cpu.R[source] = RAM.DSP_STACKS[stack * 8 + --RAM.DSP_STACK_DEPTH[stack]];
                    break;
                }
                case 16: case 17:
                    value = unchecked((ushort)(sbyte)value);
                    break;
                case 18: case 22:
                    value &= 0xFF;
                    break;
                case 19:
                    value &= 0xFEFF;
                    break;
                case 30: case 31:
                    if ((cpu.R[SR] & 0x4000) != 0)
                    {
                        int accumulator = source - 30;
                        long full = ((long)(sbyte)cpu.R[16 + accumulator] << 32) |
                            ((long)cpu.R[source] << 16) | cpu.R[28 + accumulator];
                        if (full > int.MaxValue)
                            value = 0x7FFF;
                        if (full < int.MinValue)
                            value = 0x8000;
                    }
                    break;
            }
            int result = cpu.tlb.TLB_Write_DSP(op.Immediate, value);
            if (result != 0)
                return result;
            return 0;
        }

        private static int _ASM_SRS(DSP cpu, ref ICacheEntry op)
        {
            int source = (int)op.Reg0;
            ushort value = cpu.R[source];
            switch (source)
            {
                case 12: case 13: case 14: case 15:
                {
                    int stack = source - 12;
                    if (RAM.DSP_STACK_DEPTH[stack] == 0)
                    {
                        cpu.LastError = "DSP stack underflow.";
                        return StackFault;
                    }
                    value = cpu.R[source];
                    cpu.R[source] = RAM.DSP_STACKS[stack * 8 + --RAM.DSP_STACK_DEPTH[stack]];
                    break;
                }
                case 16: case 17:
                    value = unchecked((ushort)(sbyte)value);
                    break;
                case 18: case 22:
                    value &= 0xFF;
                    break;
                case 19:
                    value &= 0xFEFF;
                    break;
                case 30: case 31:
                    if ((cpu.R[SR] & 0x4000) != 0)
                    {
                        int accumulator = source - 30;
                        long full = ((long)(sbyte)cpu.R[16 + accumulator] << 32) |
                            ((long)cpu.R[source] << 16) | cpu.R[28 + accumulator];
                        if (full > int.MaxValue)
                            value = 0x7FFF;
                        if (full < int.MinValue)
                            value = 0x8000;
                    }
                    break;
            }
            int result = cpu.tlb.TLB_Write_DSP((ushort)((cpu.R[CR] << 8) | op.Immediate), value);
            if (result != 0)
                return result;
            return 0;
        }

        private static int _ASM_SRSH(DSP cpu, ref ICacheEntry op)
        {
            int source = (int)op.Reg0;
            ushort value = cpu.R[source];
            switch (source)
            {
                case 12: case 13: case 14: case 15:
                {
                    int stack = source - 12;
                    if (RAM.DSP_STACK_DEPTH[stack] == 0)
                    {
                        cpu.LastError = "DSP stack underflow.";
                        return StackFault;
                    }
                    value = cpu.R[source];
                    cpu.R[source] = RAM.DSP_STACKS[stack * 8 + --RAM.DSP_STACK_DEPTH[stack]];
                    break;
                }
                case 16: case 17:
                    value = unchecked((ushort)(sbyte)value);
                    break;
                case 18: case 22:
                    value &= 0xFF;
                    break;
                case 19:
                    value &= 0xFEFF;
                    break;
                case 30: case 31:
                    if ((cpu.R[SR] & 0x4000) != 0)
                    {
                        int accumulator = source - 30;
                        long full = ((long)(sbyte)cpu.R[16 + accumulator] << 32) |
                            ((long)cpu.R[source] << 16) | cpu.R[28 + accumulator];
                        if (full > int.MaxValue)
                            value = 0x7FFF;
                        if (full < int.MinValue)
                            value = 0x8000;
                    }
                    break;
            }
            int result = cpu.tlb.TLB_Write_DSP((ushort)((cpu.R[CR] << 8) | op.Immediate), value);
            if (result != 0)
                return result;
            return 0;
        }

        private static int _ASM_SRR(DSP cpu, ref ICacheEntry op)
        {
            int source = (int)op.Reg0;
            ushort value = cpu.R[source];
            switch (source)
            {
                case 12: case 13: case 14: case 15:
                {
                    int stack = source - 12;
                    if (RAM.DSP_STACK_DEPTH[stack] == 0)
                    {
                        cpu.LastError = "DSP stack underflow.";
                        return StackFault;
                    }
                    value = cpu.R[source];
                    cpu.R[source] = RAM.DSP_STACKS[stack * 8 + --RAM.DSP_STACK_DEPTH[stack]];
                    break;
                }
                case 16: case 17:
                    value = unchecked((ushort)(sbyte)value);
                    break;
                case 18: case 22:
                    value &= 0xFF;
                    break;
                case 19:
                    value &= 0xFEFF;
                    break;
                case 30: case 31:
                    if ((cpu.R[SR] & 0x4000) != 0)
                    {
                        int accumulator = source - 30;
                        long full = ((long)(sbyte)cpu.R[16 + accumulator] << 32) |
                            ((long)cpu.R[source] << 16) | cpu.R[28 + accumulator];
                        if (full > int.MaxValue)
                            value = 0x7FFF;
                        if (full < int.MinValue)
                            value = 0x8000;
                    }
                    break;
            }
            int result = cpu.tlb.TLB_Write_DSP(cpu.R[op.Reg2], value);
            if (result != 0)
                return result;
            return 0;
        }

        private static int _ASM_SRRD(DSP cpu, ref ICacheEntry op)
        {
            int source = (int)op.Reg0;
            ushort value = cpu.R[source];
            switch (source)
            {
                case 12: case 13: case 14: case 15:
                {
                    int stack = source - 12;
                    if (RAM.DSP_STACK_DEPTH[stack] == 0)
                    {
                        cpu.LastError = "DSP stack underflow.";
                        return StackFault;
                    }
                    value = cpu.R[source];
                    cpu.R[source] = RAM.DSP_STACKS[stack * 8 + --RAM.DSP_STACK_DEPTH[stack]];
                    break;
                }
                case 16: case 17:
                    value = unchecked((ushort)(sbyte)value);
                    break;
                case 18: case 22:
                    value &= 0xFF;
                    break;
                case 19:
                    value &= 0xFEFF;
                    break;
                case 30: case 31:
                    if ((cpu.R[SR] & 0x4000) != 0)
                    {
                        int accumulator = source - 30;
                        long full = ((long)(sbyte)cpu.R[16 + accumulator] << 32) |
                            ((long)cpu.R[source] << 16) | cpu.R[28 + accumulator];
                        if (full > int.MaxValue)
                            value = 0x7FFF;
                        if (full < int.MinValue)
                            value = 0x8000;
                    }
                    break;
            }
            int result = cpu.tlb.TLB_Write_DSP(cpu.R[op.Reg2], value);
            if (result != 0)
                return result;
            int ar = (int)op.Reg2;
            uint address = cpu.R[ar];
            uint wrap = cpu.R[ar + 8];
            uint next = address + wrap;
            uint boundary = (address ^ next) & ((wrap | 1) << 1);
            if (boundary >= wrap + 1)
                next -= wrap + 1;
            cpu.R[ar] = (ushort)next;
            return 0;
        }

        private static int _ASM_SRRI(DSP cpu, ref ICacheEntry op)
        {
            int source = (int)op.Reg0;
            ushort value = cpu.R[source];
            switch (source)
            {
                case 12: case 13: case 14: case 15:
                {
                    int stack = source - 12;
                    if (RAM.DSP_STACK_DEPTH[stack] == 0)
                    {
                        cpu.LastError = "DSP stack underflow.";
                        return StackFault;
                    }
                    value = cpu.R[source];
                    cpu.R[source] = RAM.DSP_STACKS[stack * 8 + --RAM.DSP_STACK_DEPTH[stack]];
                    break;
                }
                case 16: case 17:
                    value = unchecked((ushort)(sbyte)value);
                    break;
                case 18: case 22:
                    value &= 0xFF;
                    break;
                case 19:
                    value &= 0xFEFF;
                    break;
                case 30: case 31:
                    if ((cpu.R[SR] & 0x4000) != 0)
                    {
                        int accumulator = source - 30;
                        long full = ((long)(sbyte)cpu.R[16 + accumulator] << 32) |
                            ((long)cpu.R[source] << 16) | cpu.R[28 + accumulator];
                        if (full > int.MaxValue)
                            value = 0x7FFF;
                        if (full < int.MinValue)
                            value = 0x8000;
                    }
                    break;
            }
            int result = cpu.tlb.TLB_Write_DSP(cpu.R[op.Reg2], value);
            if (result != 0)
                return result;
            int ar = (int)op.Reg2;
            uint address = cpu.R[ar];
            uint wrap = cpu.R[ar + 8];
            uint next = address + 1;
            if ((address ^ next) >= ((wrap | 1) << 1) + 1)
                next -= wrap + 1;
            cpu.R[ar] = (ushort)next;
            return 0;
        }

        private static int _ASM_SRRN(DSP cpu, ref ICacheEntry op)
        {
            int source = (int)op.Reg0;
            ushort value = cpu.R[source];
            switch (source)
            {
                case 12: case 13: case 14: case 15:
                {
                    int stack = source - 12;
                    if (RAM.DSP_STACK_DEPTH[stack] == 0)
                    {
                        cpu.LastError = "DSP stack underflow.";
                        return StackFault;
                    }
                    value = cpu.R[source];
                    cpu.R[source] = RAM.DSP_STACKS[stack * 8 + --RAM.DSP_STACK_DEPTH[stack]];
                    break;
                }
                case 16: case 17:
                    value = unchecked((ushort)(sbyte)value);
                    break;
                case 18: case 22:
                    value &= 0xFF;
                    break;
                case 19:
                    value &= 0xFEFF;
                    break;
                case 30: case 31:
                    if ((cpu.R[SR] & 0x4000) != 0)
                    {
                        int accumulator = source - 30;
                        long full = ((long)(sbyte)cpu.R[16 + accumulator] << 32) |
                            ((long)cpu.R[source] << 16) | cpu.R[28 + accumulator];
                        if (full > int.MaxValue)
                            value = 0x7FFF;
                        if (full < int.MinValue)
                            value = 0x8000;
                    }
                    break;
            }
            int result = cpu.tlb.TLB_Write_DSP(cpu.R[op.Reg2], value);
            if (result != 0)
                return result;
            int ar = (int)op.Reg2;
            uint address = cpu.R[ar];
            uint wrap = cpu.R[ar + 8];
            int step = (short)cpu.R[ar + 4];
            uint next = unchecked(address + (uint)step);
            uint boundary = (address ^ next ^ (uint)step) & ((wrap | 1) << 1);
            bool forward = step >= 0;
            if (forward)
            {
                if (boundary >= wrap + 1)
                    next -= wrap + 1;
            }
            else if ((((next + wrap + 1) ^ next) & boundary) < wrap + 1)
                next += wrap + 1;
            cpu.R[ar] = (ushort)next;
            return 0;
        }

        private static int _ASM_SI(DSP cpu, ref ICacheEntry op)
        {
            return cpu.tlb.TLB_Write_DSP((ushort)op.Reg2, op.Immediate);
        }

        private static int _ASM_IAR(DSP cpu, ref ICacheEntry op)
        {
            int ar = (int)op.Reg0;
            uint address = cpu.R[ar];
            uint wrap = cpu.R[ar + 8];
            uint next = address + 1;
            if ((address ^ next) >= ((wrap | 1) << 1) + 1)
                next -= wrap + 1;
            cpu.R[ar] = (ushort)next;
            return 0;
        }

        private static int _ASM_DAR(DSP cpu, ref ICacheEntry op)
        {
            int ar = (int)op.Reg0;
            uint address = cpu.R[ar];
            uint wrap = cpu.R[ar + 8];
            uint next = address + wrap;
            uint boundary = (address ^ next) & ((wrap | 1) << 1);
            if (boundary >= wrap + 1)
                next -= wrap + 1;
            cpu.R[ar] = (ushort)next;
            return 0;
        }

        private static int _ASM_ADDARN(DSP cpu, ref ICacheEntry op)
        {
            int ar = (int)op.Reg0;
            uint address = cpu.R[ar];
            uint wrap = cpu.R[ar + 8];
            int step = (short)cpu.R[op.Reg1];
            uint next = unchecked(address + (uint)step);
            uint boundary = (address ^ next ^ (uint)step) & ((wrap | 1) << 1);
            bool forward = step >= 0;
            if (forward)
            {
                if (boundary >= wrap + 1)
                    next -= wrap + 1;
            }
            else if ((((next + wrap + 1) ^ next) & boundary) < wrap + 1)
                next += wrap + 1;
            cpu.R[ar] = (ushort)next;
            return 0;
        }

        private static int _ASM_SUBARN(DSP cpu, ref ICacheEntry op)
        {
            int ar = (int)op.Reg0;
            uint address = cpu.R[ar];
            uint wrap = cpu.R[ar + 8];
            int step = (short)cpu.R[op.Reg1];
            uint next = unchecked(address - (uint)step);
            uint boundary = (address ^ next ^ ~(uint)step) & ((wrap | 1) << 1);
            bool forward = step < 0 && step != short.MinValue;
            if (forward)
            {
                if (boundary >= wrap + 1)
                    next -= wrap + 1;
            }
            else if ((((next + wrap + 1) ^ next) & boundary) < wrap + 1)
                next += wrap + 1;
            cpu.R[ar] = (ushort)next;
            return 0;
        }

        private static int _ASM_M0(DSP cpu, ref ICacheEntry op)
        {
            cpu.R[SR] |= 0x2000;
            return 0;
        }

        private static int _ASM_M2(DSP cpu, ref ICacheEntry op)
        {
            cpu.R[SR] &= 0xDFFF;
            return 0;
        }

        private static int _ASM_SET15(DSP cpu, ref ICacheEntry op)
        {
            cpu.R[SR] |= 0x8000;
            return 0;
        }

        private static int _ASM_CLR15(DSP cpu, ref ICacheEntry op)
        {
            cpu.R[SR] &= 0x7FFF;
            return 0;
        }

        private static int _ASM_SET16(DSP cpu, ref ICacheEntry op)
        {
            cpu.R[SR] &= 0xBFFF;
            return 0;
        }

        private static int _ASM_SET40(DSP cpu, ref ICacheEntry op)
        {
            cpu.R[SR] |= 0x4000;
            return 0;
        }

        private static int _ASM_SBSET(DSP cpu, ref ICacheEntry op)
        {
            cpu.R[SR] |= (ushort)op.Reg0;
            return 0;
        }

        private static int _ASM_SBCLR(DSP cpu, ref ICacheEntry op)
        {
            cpu.R[SR] &= (ushort)~op.Reg0;
            return 0;
        }

        private static int _ASM_ANDF(DSP cpu, ref ICacheEntry op)
        {
            bool zero = (cpu.R[30 + op.Reg0] & op.Immediate) == 0;
            cpu.R[SR] = (ushort)((cpu.R[SR] & ~0x40) | (zero ? 0x40 : 0));
            return 0;
        }

        private static int _ASM_ANDCF(DSP cpu, ref ICacheEntry op)
        {
            bool zero = (cpu.R[30 + op.Reg0] & op.Immediate) == op.Immediate;
            cpu.R[SR] = (ushort)((cpu.R[SR] & ~0x40) | (zero ? 0x40 : 0));
            return 0;
        }

        private static int _ASM_JMP(DSP cpu, ref ICacheEntry op)
        {
            ushort status = cpu.R[SR];
            bool taken = op.Flags switch
            {
                0 => ((status >> 2 ^ status) & 2) == 0,
                1 => ((status >> 2 ^ status) & 2) != 0,
                2 => ((status >> 2 ^ status) & 2) == 0 && (status & 4) == 0,
                3 => ((status >> 2 ^ status) & 2) != 0 || (status & 4) != 0,
                4 => (status & 4) == 0,
                5 => (status & 4) != 0,
                6 => (status & 1) == 0,
                7 => (status & 1) != 0,
                8 => (status & 16) == 0,
                9 => (status & 16) != 0,
                10 => (status & 48) != 0 && (status & 4) == 0,
                11 => (status & 48) == 0 || (status & 4) != 0,
                12 => (status & 64) == 0,
                13 => (status & 64) != 0,
                14 => (status & 2) != 0,
                _ => true
            };
            if (!taken)
                return 0;
            cpu.Branch(op.Immediate);
            return 0;
        }

        private static int _ASM_JR(DSP cpu, ref ICacheEntry op)
        {
            ushort status = cpu.R[SR];
            bool taken = op.Flags switch
            {
                0 => ((status >> 2 ^ status) & 2) == 0,
                1 => ((status >> 2 ^ status) & 2) != 0,
                2 => ((status >> 2 ^ status) & 2) == 0 && (status & 4) == 0,
                3 => ((status >> 2 ^ status) & 2) != 0 || (status & 4) != 0,
                4 => (status & 4) == 0,
                5 => (status & 4) != 0,
                6 => (status & 1) == 0,
                7 => (status & 1) != 0,
                8 => (status & 16) == 0,
                9 => (status & 16) != 0,
                10 => (status & 48) != 0 && (status & 4) == 0,
                11 => (status & 48) == 0 || (status & 4) != 0,
                12 => (status & 64) == 0,
                13 => (status & 64) != 0,
                14 => (status & 2) != 0,
                _ => true
            };
            if (!taken)
                return 0;
            cpu.Branch(cpu.R[op.Reg0]);
            return 0;
        }

        private static int _ASM_CALL(DSP cpu, ref ICacheEntry op)
        {
            ushort status = cpu.R[SR];
            bool taken = op.Flags switch
            {
                0 => ((status >> 2 ^ status) & 2) == 0,
                1 => ((status >> 2 ^ status) & 2) != 0,
                2 => ((status >> 2 ^ status) & 2) == 0 && (status & 4) == 0,
                3 => ((status >> 2 ^ status) & 2) != 0 || (status & 4) != 0,
                4 => (status & 4) == 0,
                5 => (status & 4) != 0,
                6 => (status & 1) == 0,
                7 => (status & 1) != 0,
                8 => (status & 16) == 0,
                9 => (status & 16) != 0,
                10 => (status & 48) != 0 && (status & 4) == 0,
                11 => (status & 48) == 0 || (status & 4) != 0,
                12 => (status & 64) == 0,
                13 => (status & 64) != 0,
                14 => (status & 2) != 0,
                _ => true
            };
            if (!taken)
                return 0;
            if (RAM.DSP_STACK_DEPTH[0] == 8)
            {
                cpu.LastError = "DSP call stack overflow.";
                return StackFault;
            }
            RAM.DSP_STACKS[RAM.DSP_STACK_DEPTH[0]++] = cpu.R[12];
            cpu.R[12] = unchecked((ushort)(cpu.runState->BaseAddress + cpu.runState->GlobalIndex + op.Width));
            cpu.Branch(op.Immediate);
            return 0;
        }

        private static int _ASM_CALLR(DSP cpu, ref ICacheEntry op)
        {
            ushort status = cpu.R[SR];
            bool taken = op.Flags switch
            {
                0 => ((status >> 2 ^ status) & 2) == 0,
                1 => ((status >> 2 ^ status) & 2) != 0,
                2 => ((status >> 2 ^ status) & 2) == 0 && (status & 4) == 0,
                3 => ((status >> 2 ^ status) & 2) != 0 || (status & 4) != 0,
                4 => (status & 4) == 0,
                5 => (status & 4) != 0,
                6 => (status & 1) == 0,
                7 => (status & 1) != 0,
                8 => (status & 16) == 0,
                9 => (status & 16) != 0,
                10 => (status & 48) != 0 && (status & 4) == 0,
                11 => (status & 48) == 0 || (status & 4) != 0,
                12 => (status & 64) == 0,
                13 => (status & 64) != 0,
                14 => (status & 2) != 0,
                _ => true
            };
            if (!taken)
                return 0;
            if (RAM.DSP_STACK_DEPTH[0] == 8)
            {
                cpu.LastError = "DSP call stack overflow.";
                return StackFault;
            }
            ushort target = cpu.R[op.Reg0];
            RAM.DSP_STACKS[RAM.DSP_STACK_DEPTH[0]++] = cpu.R[12];
            cpu.R[12] = unchecked((ushort)(cpu.runState->BaseAddress + cpu.runState->GlobalIndex + op.Width));
            cpu.Branch(target);
            return 0;
        }

        private static int _ASM_RET(DSP cpu, ref ICacheEntry op)
        {
            ushort status = cpu.R[SR];
            bool taken = op.Flags switch
            {
                0 => ((status >> 2 ^ status) & 2) == 0,
                1 => ((status >> 2 ^ status) & 2) != 0,
                2 => ((status >> 2 ^ status) & 2) == 0 && (status & 4) == 0,
                3 => ((status >> 2 ^ status) & 2) != 0 || (status & 4) != 0,
                4 => (status & 4) == 0,
                5 => (status & 4) != 0,
                6 => (status & 1) == 0,
                7 => (status & 1) != 0,
                8 => (status & 16) == 0,
                9 => (status & 16) != 0,
                10 => (status & 48) != 0 && (status & 4) == 0,
                11 => (status & 48) == 0 || (status & 4) != 0,
                12 => (status & 64) == 0,
                13 => (status & 64) != 0,
                14 => (status & 2) != 0,
                _ => true
            };
            if (!taken)
                return 0;
            if (RAM.DSP_STACK_DEPTH[0] == 0)
            {
                cpu.LastError = "DSP return stack underflow.";
                return StackFault;
            }
            cpu.Branch(cpu.R[12]);
            cpu.R[12] = RAM.DSP_STACKS[--RAM.DSP_STACK_DEPTH[0]];
            return 0;
        }

        private static int _ASM_RTI(DSP cpu, ref ICacheEntry op)
        {
            ushort status = cpu.R[SR];
            bool taken = op.Flags switch
            {
                0 => ((status >> 2 ^ status) & 2) == 0,
                1 => ((status >> 2 ^ status) & 2) != 0,
                2 => ((status >> 2 ^ status) & 2) == 0 && (status & 4) == 0,
                3 => ((status >> 2 ^ status) & 2) != 0 || (status & 4) != 0,
                4 => (status & 4) == 0,
                5 => (status & 4) != 0,
                6 => (status & 1) == 0,
                7 => (status & 1) != 0,
                8 => (status & 16) == 0,
                9 => (status & 16) != 0,
                10 => (status & 48) != 0 && (status & 4) == 0,
                11 => (status & 48) == 0 || (status & 4) != 0,
                12 => (status & 64) == 0,
                13 => (status & 64) != 0,
                14 => (status & 2) != 0,
                _ => true
            };
            if (!taken)
                return 0;
            if (RAM.DSP_STACK_DEPTH[0] == 0 || RAM.DSP_STACK_DEPTH[1] == 0)
            {
                cpu.LastError = "DSP return stack underflow.";
                return StackFault;
            }
            cpu.Branch(cpu.R[12]);
            cpu.R[12] = RAM.DSP_STACKS[--RAM.DSP_STACK_DEPTH[0]];
            cpu.R[SR] = cpu.R[13];
            cpu.R[13] = RAM.DSP_STACKS[8 + --RAM.DSP_STACK_DEPTH[1]];
            return 0;
        }

        private static int _ASM_IF(DSP cpu, ref ICacheEntry op)
        {
            ushort status = cpu.R[SR];
            bool taken = op.Flags switch
            {
                0 => ((status >> 2 ^ status) & 2) == 0,
                1 => ((status >> 2 ^ status) & 2) != 0,
                2 => ((status >> 2 ^ status) & 2) == 0 && (status & 4) == 0,
                3 => ((status >> 2 ^ status) & 2) != 0 || (status & 4) != 0,
                4 => (status & 4) == 0,
                5 => (status & 4) != 0,
                6 => (status & 1) == 0,
                7 => (status & 1) != 0,
                8 => (status & 16) == 0,
                9 => (status & 16) != 0,
                10 => (status & 48) != 0 && (status & 4) == 0,
                11 => (status & 48) == 0 || (status & 4) != 0,
                12 => (status & 64) == 0,
                13 => (status & 64) != 0,
                14 => (status & 2) != 0,
                _ => true
            };
            if (taken)
                return 0;
            ushort end = unchecked((ushort)(cpu.runState->BaseAddress + cpu.runState->GlobalIndex + op.Width));
            int result = cpu.tlb.TLB_Read_DSP(end, true, out ushort word);
            if (result != 0)
                return result;
            int width = Assembly.WidthTable[word];
            if (width == 0)
            {
                cpu.LastError = $"Cannot skip unknown DSP instruction at 0x{end:X4}.";
                return UnknownInstruction;
            }
            cpu.Branch((ushort)(end + width));
            return 0;
        }

        private static int _ASM_LOOP(DSP cpu, ref ICacheEntry op)
        {
            int source = (int)op.Reg0;
            ushort value = cpu.R[source];
            switch (source)
            {
                case 12: case 13: case 14: case 15:
                {
                    int stack = source - 12;
                    if (RAM.DSP_STACK_DEPTH[stack] == 0)
                    {
                        cpu.LastError = "DSP stack underflow.";
                        return StackFault;
                    }
                    value = cpu.R[source];
                    cpu.R[source] = RAM.DSP_STACKS[stack * 8 + --RAM.DSP_STACK_DEPTH[stack]];
                    break;
                }
                case 16: case 17:
                    value = unchecked((ushort)(sbyte)value);
                    break;
                case 18: case 22:
                    value &= 0xFF;
                    break;
                case 19:
                    value &= 0xFEFF;
                    break;
                case 30: case 31:
                    if ((cpu.R[SR] & 0x4000) != 0)
                    {
                        int accumulator = source - 30;
                        long full = ((long)(sbyte)cpu.R[16 + accumulator] << 32) |
                            ((long)cpu.R[source] << 16) | cpu.R[28 + accumulator];
                        if (full > int.MaxValue)
                            value = 0x7FFF;
                        if (full < int.MinValue)
                            value = 0x8000;
                    }
                    break;
            }
            ushort end = unchecked((ushort)(cpu.runState->BaseAddress + cpu.runState->GlobalIndex + op.Width));
            if (value == 0)
            {
                int skipResult = cpu.tlb.TLB_Read_DSP(end, true, out ushort skipWord);
                if (skipResult != 0)
                    return skipResult;
                int skipWidth = Assembly.WidthTable[skipWord];
                if (skipWidth == 0)
                {
                    cpu.LastError = $"Cannot skip unknown DSP instruction at 0x{end:X4}.";
                    return UnknownInstruction;
                }
                cpu.Branch((ushort)(end + skipWidth));
                return 0;
            }
            if (RAM.DSP_STACK_DEPTH[0] == 8 || RAM.DSP_STACK_DEPTH[2] == 4 || RAM.DSP_STACK_DEPTH[3] == 4)
            {
                cpu.LastError = "DSP loop stack overflow.";
                return StackFault;
            }
            int result = cpu.tlb.TLB_Read_DSP(end, true, out ushort word);
            if (result != 0)
                return result;
            int width = Assembly.WidthTable[word];
            if (width == 0)
            {
                cpu.LastError = $"Cannot loop unknown DSP instruction at 0x{end:X4}.";
                return UnknownInstruction;
            }
            end = (ushort)(end + width - 1);
            RAM.DSP_STACKS[RAM.DSP_STACK_DEPTH[0]++] = cpu.R[12];
            RAM.DSP_STACKS[16 + RAM.DSP_STACK_DEPTH[2]++] = cpu.R[14];
            RAM.DSP_STACKS[24 + RAM.DSP_STACK_DEPTH[3]++] = cpu.R[15];
            cpu.R[12] = unchecked((ushort)(cpu.runState->BaseAddress + cpu.runState->GlobalIndex + op.Width));
            cpu.R[14] = end;
            cpu.R[15] = value;
            return 0;
        }

        private static int _ASM_LOOPI(DSP cpu, ref ICacheEntry op)
        {
            ushort value = (ushort)op.Reserved;
            ushort end = unchecked((ushort)(cpu.runState->BaseAddress + cpu.runState->GlobalIndex + op.Width));
            if (value == 0)
            {
                int skipResult = cpu.tlb.TLB_Read_DSP(end, true, out ushort skipWord);
                if (skipResult != 0)
                    return skipResult;
                int skipWidth = Assembly.WidthTable[skipWord];
                if (skipWidth == 0)
                {
                    cpu.LastError = $"Cannot skip unknown DSP instruction at 0x{end:X4}.";
                    return UnknownInstruction;
                }
                cpu.Branch((ushort)(end + skipWidth));
                return 0;
            }
            if (RAM.DSP_STACK_DEPTH[0] == 8 || RAM.DSP_STACK_DEPTH[2] == 4 || RAM.DSP_STACK_DEPTH[3] == 4)
            {
                cpu.LastError = "DSP loop stack overflow.";
                return StackFault;
            }
            int result = cpu.tlb.TLB_Read_DSP(end, true, out ushort word);
            if (result != 0)
                return result;
            int width = Assembly.WidthTable[word];
            if (width == 0)
            {
                cpu.LastError = $"Cannot loop unknown DSP instruction at 0x{end:X4}.";
                return UnknownInstruction;
            }
            end = (ushort)(end + width - 1);
            RAM.DSP_STACKS[RAM.DSP_STACK_DEPTH[0]++] = cpu.R[12];
            RAM.DSP_STACKS[16 + RAM.DSP_STACK_DEPTH[2]++] = cpu.R[14];
            RAM.DSP_STACKS[24 + RAM.DSP_STACK_DEPTH[3]++] = cpu.R[15];
            cpu.R[12] = unchecked((ushort)(cpu.runState->BaseAddress + cpu.runState->GlobalIndex + op.Width));
            cpu.R[14] = end;
            cpu.R[15] = value;
            return 0;
        }

        private static int _ASM_BLOOP(DSP cpu, ref ICacheEntry op)
        {
            int source = (int)op.Reg0;
            ushort value = cpu.R[source];
            switch (source)
            {
                case 12: case 13: case 14: case 15:
                {
                    int stack = source - 12;
                    if (RAM.DSP_STACK_DEPTH[stack] == 0)
                    {
                        cpu.LastError = "DSP stack underflow.";
                        return StackFault;
                    }
                    value = cpu.R[source];
                    cpu.R[source] = RAM.DSP_STACKS[stack * 8 + --RAM.DSP_STACK_DEPTH[stack]];
                    break;
                }
                case 16: case 17:
                    value = unchecked((ushort)(sbyte)value);
                    break;
                case 18: case 22:
                    value &= 0xFF;
                    break;
                case 19:
                    value &= 0xFEFF;
                    break;
                case 30: case 31:
                    if ((cpu.R[SR] & 0x4000) != 0)
                    {
                        int accumulator = source - 30;
                        long full = ((long)(sbyte)cpu.R[16 + accumulator] << 32) |
                            ((long)cpu.R[source] << 16) | cpu.R[28 + accumulator];
                        if (full > int.MaxValue)
                            value = 0x7FFF;
                        if (full < int.MinValue)
                            value = 0x8000;
                    }
                    break;
            }
            ushort end = op.Immediate;
            if (value == 0)
            {
                int skipResult = cpu.tlb.TLB_Read_DSP(end, true, out ushort skipWord);
                if (skipResult != 0)
                    return skipResult;
                int skipWidth = Assembly.WidthTable[skipWord];
                if (skipWidth == 0)
                {
                    cpu.LastError = $"Cannot skip unknown DSP instruction at 0x{end:X4}.";
                    return UnknownInstruction;
                }
                cpu.Branch((ushort)(end + skipWidth));
                return 0;
            }
            if (RAM.DSP_STACK_DEPTH[0] == 8 || RAM.DSP_STACK_DEPTH[2] == 4 || RAM.DSP_STACK_DEPTH[3] == 4)
            {
                cpu.LastError = "DSP loop stack overflow.";
                return StackFault;
            }
            RAM.DSP_STACKS[RAM.DSP_STACK_DEPTH[0]++] = cpu.R[12];
            RAM.DSP_STACKS[16 + RAM.DSP_STACK_DEPTH[2]++] = cpu.R[14];
            RAM.DSP_STACKS[24 + RAM.DSP_STACK_DEPTH[3]++] = cpu.R[15];
            cpu.R[12] = unchecked((ushort)(cpu.runState->BaseAddress + cpu.runState->GlobalIndex + op.Width));
            cpu.R[14] = end;
            cpu.R[15] = value;
            return 0;
        }

        private static int _ASM_BLOOPI(DSP cpu, ref ICacheEntry op)
        {
            ushort value = (ushort)op.Reserved;
            ushort end = op.Immediate;
            if (value == 0)
            {
                int skipResult = cpu.tlb.TLB_Read_DSP(end, true, out ushort skipWord);
                if (skipResult != 0)
                    return skipResult;
                int skipWidth = Assembly.WidthTable[skipWord];
                if (skipWidth == 0)
                {
                    cpu.LastError = $"Cannot skip unknown DSP instruction at 0x{end:X4}.";
                    return UnknownInstruction;
                }
                cpu.Branch((ushort)(end + skipWidth));
                return 0;
            }
            if (RAM.DSP_STACK_DEPTH[0] == 8 || RAM.DSP_STACK_DEPTH[2] == 4 || RAM.DSP_STACK_DEPTH[3] == 4)
            {
                cpu.LastError = "DSP loop stack overflow.";
                return StackFault;
            }
            RAM.DSP_STACKS[RAM.DSP_STACK_DEPTH[0]++] = cpu.R[12];
            RAM.DSP_STACKS[16 + RAM.DSP_STACK_DEPTH[2]++] = cpu.R[14];
            RAM.DSP_STACKS[24 + RAM.DSP_STACK_DEPTH[3]++] = cpu.R[15];
            cpu.R[12] = unchecked((ushort)(cpu.runState->BaseAddress + cpu.runState->GlobalIndex + op.Width));
            cpu.R[14] = end;
            cpu.R[15] = value;
            return 0;
        }

        // Accumulator arithmetic, comparisons, moves, logic and shifts.
        // Operands come from DSP16.FetchRegs; these handlers never decode the opcode.
        // AC.h is a sign-extended byte; AC.m and AC.l are unsigned 16-bit words.
        // SR bits 0..5 describe the current result; bit 7 retains overflow history.
        // ADD: 40-bit addition; preserve LZ and sticky overflow.
        private static int _ASM_ADD(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long left = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            int source = (int)op.Reg1;
            long right = ((long)(sbyte)cpu.R[16 + source] << 32) |
                ((long)cpu.R[30 + source] << 16) | cpu.R[28 + source];
            long result = ((left + right) << 24) >> 24;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                ((ulong)left > (ulong)result ? 1 : 0) |
                (((left ^ result) & (right ^ result)) < 0 ? 0x82 : 0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // ADDAX: 40-bit addition; preserve LZ and sticky overflow.
        private static int _ASM_ADDAX(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long left = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            int source = (int)op.Reg1;
            long right = ((long)(short)cpu.R[26 + source] << 16) | cpu.R[24 + source];
            long result = ((left + right) << 24) >> 24;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                ((ulong)left > (ulong)result ? 1 : 0) |
                (((left ^ result) & (right ^ result)) < 0 ? 0x82 : 0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // ADDAXL: 40-bit addition; preserve LZ and sticky overflow.
        private static int _ASM_ADDAXL(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long left = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            long right = cpu.R[24 + op.Reg1];
            long result = ((left + right) << 24) >> 24;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                ((ulong)left > (ulong)result ? 1 : 0) |
                (((left ^ result) & (right ^ result)) < 0 ? 0x82 : 0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // ADDI: 40-bit addition; preserve LZ and sticky overflow.
        private static int _ASM_ADDI(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long left = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            long right = (long)(short)op.Immediate << 16;
            long result = ((left + right) << 24) >> 24;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                ((ulong)left > (ulong)result ? 1 : 0) |
                (((left ^ result) & (right ^ result)) < 0 ? 0x82 : 0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // ADDIS: 40-bit addition; preserve LZ and sticky overflow.
        private static int _ASM_ADDIS(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long left = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            long right = (long)(short)op.Immediate << 16;
            long result = ((left + right) << 24) >> 24;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                ((ulong)left > (ulong)result ? 1 : 0) |
                (((left ^ result) & (right ^ result)) < 0 ? 0x82 : 0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // ADDR: 40-bit addition; preserve LZ and sticky overflow.
        private static int _ASM_ADDR(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long left = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            long right = (long)(short)cpu.R[op.Reg1] << 16;
            long result = ((left + right) << 24) >> 24;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                ((ulong)left > (ulong)result ? 1 : 0) |
                (((left ^ result) & (right ^ result)) < 0 ? 0x82 : 0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // SUB: 40-bit subtraction; preserve LZ and sticky overflow.
        private static int _ASM_SUB(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long left = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            int source = (int)op.Reg1;
            long right = ((long)(sbyte)cpu.R[16 + source] << 32) |
                ((long)cpu.R[30 + source] << 16) | cpu.R[28 + source];
            long result = ((left - right) << 24) >> 24;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                ((ulong)left >= (ulong)result ? 1 : 0) |
                (((left ^ right) & (left ^ result)) < 0 ? 0x82 : 0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // SUBAX: 40-bit subtraction; preserve LZ and sticky overflow.
        private static int _ASM_SUBAX(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long left = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            int source = (int)op.Reg1;
            long right = ((long)(short)cpu.R[26 + source] << 16) | cpu.R[24 + source];
            long result = ((left - right) << 24) >> 24;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                ((ulong)left >= (ulong)result ? 1 : 0) |
                (((left ^ right) & (left ^ result)) < 0 ? 0x82 : 0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // SUBR: 40-bit subtraction; preserve LZ and sticky overflow.
        private static int _ASM_SUBR(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long left = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            long right = (long)(short)cpu.R[op.Reg1] << 16;
            long result = ((left - right) << 24) >> 24;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                ((ulong)left >= (ulong)result ? 1 : 0) |
                (((left ^ right) & (left ^ result)) < 0 ? 0x82 : 0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // INC: 40-bit addition; preserve LZ and sticky overflow.
        private static int _ASM_INC(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long left = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            const long right = 1;
            long result = ((left + right) << 24) >> 24;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                ((ulong)left > (ulong)result ? 1 : 0) |
                (((left ^ result) & (right ^ result)) < 0 ? 0x82 : 0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // INCM: 40-bit addition; preserve LZ and sticky overflow.
        private static int _ASM_INCM(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long left = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            const long right = 0x10000;
            long result = ((left + right) << 24) >> 24;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                ((ulong)left > (ulong)result ? 1 : 0) |
                (((left ^ result) & (right ^ result)) < 0 ? 0x82 : 0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // DEC: 40-bit subtraction; preserve LZ and sticky overflow.
        private static int _ASM_DEC(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long left = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            const long right = 1;
            long result = ((left - right) << 24) >> 24;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                ((ulong)left >= (ulong)result ? 1 : 0) |
                (((left ^ right) & (left ^ result)) < 0 ? 0x82 : 0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // DECM: 40-bit subtraction; preserve LZ and sticky overflow.
        private static int _ASM_DECM(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long left = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            const long right = 0x10000;
            long result = ((left - right) << 24) >> 24;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                ((ulong)left >= (ulong)result ? 1 : 0) |
                (((left ^ right) & (left ^ result)) < 0 ? 0x82 : 0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // CMP: 40-bit comparison; preserve LZ and sticky overflow.
        private static int _ASM_CMP(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long left = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            int source = (int)op.Reg1;
            long right = ((long)(sbyte)cpu.R[16 + source] << 32) |
                ((long)cpu.R[30 + source] << 16) | cpu.R[28 + source];
            long result = ((left - right) << 24) >> 24;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                ((ulong)left >= (ulong)result ? 1 : 0) |
                (((left ^ right) & (left ^ result)) < 0 ? 0x82 : 0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // CMPAXH: 40-bit comparison; preserve LZ and sticky overflow.
        private static int _ASM_CMPAXH(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long left = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            long right = (long)(short)cpu.R[op.Reg1] << 16;
            long result = ((left - right) << 24) >> 24;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                ((ulong)left >= (ulong)result ? 1 : 0) |
                (((left ^ right) & (left ^ result)) < 0 ? 0x82 : 0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // CMPI: 40-bit comparison; preserve LZ and sticky overflow.
        private static int _ASM_CMPI(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long left = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            long right = (long)(short)op.Immediate << 16;
            long result = ((left - right) << 24) >> 24;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                ((ulong)left >= (ulong)result ? 1 : 0) |
                (((left ^ right) & (left ^ result)) < 0 ? 0x82 : 0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // CMPIS: 40-bit comparison; preserve LZ and sticky overflow.
        private static int _ASM_CMPIS(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long left = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            long right = (long)(short)op.Immediate << 16;
            long result = ((left - right) << 24) >> 24;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                ((ulong)left >= (ulong)result ? 1 : 0) |
                (((left ^ right) & (left ^ result)) < 0 ? 0x82 : 0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // NEG: negate the full accumulator, including 40-bit overflow.
        private static int _ASM_NEG(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long left = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            long result = ((-left) << 24) >> 24;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (left == 0 ? 1 : 0) | (left == -0x8000000000L ? 0x82 : 0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // CLR: clear all three accumulator parts.
        private static int _ASM_CLR(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            cpu.R[16 + destination] = 0;
            cpu.R[30 + destination] = 0;
            cpu.R[28 + destination] = 0;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) | 0x24);
            return 0;
        }

        // CLRP: the product's two middle words cancel through its high byte.
        private static int _ASM_CLRP(DSP cpu, ref ICacheEntry op)
        {
            cpu.R[20] = 0;
            cpu.R[21] = 0xFFF0;
            cpu.R[22] = 0x00FF;
            cpu.R[23] = 0x0010;
            return 0;
        }

        // ABS: retain the minimum negative value on 40-bit wrap.
        private static int _ASM_ABS(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long left = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            long result = ((left < 0 ? -left : left) << 24) >> 24;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // CLRL: round the accumulator to an even middle word, then clear the low word.
        private static int _ASM_CLRL(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long left = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            long result = ((left + 0x7FFF + ((left >> 16) & 1)) & ~0xFFFFL);
            result = (result << 24) >> 24;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // TST: update flags without modifying the accumulator.
        private static int _ASM_TST(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long result = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // TSTAXH: flags reflect the signed 16-bit auxiliary high word.
        private static int _ASM_TSTAXH(DSP cpu, ref ICacheEntry op)
        {
            short result = (short)cpu.R[op.Reg0];
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (((result ^ (result << 1)) & 0x8000) == 0 ? 32 : 0));
            return 0;
        }

        // MOV: write the full accumulator independently of load/store sign-extension mode.
        private static int _ASM_MOV(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            int source = (int)op.Reg1;
            long result = ((long)(sbyte)cpu.R[16 + source] << 32) |
                ((long)cpu.R[30 + source] << 16) | cpu.R[28 + source];
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // MOVAX: write the full accumulator independently of load/store sign-extension mode.
        private static int _ASM_MOVAX(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            int source = (int)op.Reg1;
            long result = ((long)(short)cpu.R[26 + source] << 16) | cpu.R[24 + source];
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // MOVR: write the full accumulator independently of load/store sign-extension mode.
        private static int _ASM_MOVR(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long result = (long)(short)cpu.R[op.Reg1] << 16;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // ANDI: change only AC.m; Z/S/TB use that word, AS uses all 40 bits.
        private static int _ASM_ANDI(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            short result = (short)(cpu.R[30 + destination] & op.Immediate);
            cpu.R[30 + destination] = (ushort)result;
            long accumulator = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (accumulator != (int)accumulator ? 16 : 0) |
                (((result ^ (result << 1)) & 0x8000) == 0 ? 32 : 0));
            return 0;
        }

        // ORI: change only AC.m; Z/S/TB use that word, AS uses all 40 bits.
        private static int _ASM_ORI(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            short result = (short)(cpu.R[30 + destination] | op.Immediate);
            cpu.R[30 + destination] = (ushort)result;
            long accumulator = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (accumulator != (int)accumulator ? 16 : 0) |
                (((result ^ (result << 1)) & 0x8000) == 0 ? 32 : 0));
            return 0;
        }

        // XORI: change only AC.m; Z/S/TB use that word, AS uses all 40 bits.
        private static int _ASM_XORI(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            short result = (short)(cpu.R[30 + destination] ^ op.Immediate);
            cpu.R[30 + destination] = (ushort)result;
            long accumulator = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (accumulator != (int)accumulator ? 16 : 0) |
                (((result ^ (result << 1)) & 0x8000) == 0 ? 32 : 0));
            return 0;
        }

        // ANDR: change only AC.m; Z/S/TB use that word, AS uses all 40 bits.
        private static int _ASM_ANDR(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            short result = (short)(cpu.R[30 + destination] & cpu.R[26 + op.Reg1]);
            cpu.R[30 + destination] = (ushort)result;
            long accumulator = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (accumulator != (int)accumulator ? 16 : 0) |
                (((result ^ (result << 1)) & 0x8000) == 0 ? 32 : 0));
            return 0;
        }

        // ORR: change only AC.m; Z/S/TB use that word, AS uses all 40 bits.
        private static int _ASM_ORR(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            short result = (short)(cpu.R[30 + destination] | cpu.R[26 + op.Reg1]);
            cpu.R[30 + destination] = (ushort)result;
            long accumulator = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (accumulator != (int)accumulator ? 16 : 0) |
                (((result ^ (result << 1)) & 0x8000) == 0 ? 32 : 0));
            return 0;
        }

        // XORR: change only AC.m; Z/S/TB use that word, AS uses all 40 bits.
        private static int _ASM_XORR(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            short result = (short)(cpu.R[30 + destination] ^ cpu.R[26 + op.Reg1]);
            cpu.R[30 + destination] = (ushort)result;
            long accumulator = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (accumulator != (int)accumulator ? 16 : 0) |
                (((result ^ (result << 1)) & 0x8000) == 0 ? 32 : 0));
            return 0;
        }

        // ANDC: change only AC.m; Z/S/TB use that word, AS uses all 40 bits.
        private static int _ASM_ANDC(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            short result = (short)(cpu.R[30 + destination] & cpu.R[30 + op.Reg1]);
            cpu.R[30 + destination] = (ushort)result;
            long accumulator = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (accumulator != (int)accumulator ? 16 : 0) |
                (((result ^ (result << 1)) & 0x8000) == 0 ? 32 : 0));
            return 0;
        }

        // ORC: change only AC.m; Z/S/TB use that word, AS uses all 40 bits.
        private static int _ASM_ORC(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            short result = (short)(cpu.R[30 + destination] | cpu.R[30 + op.Reg1]);
            cpu.R[30 + destination] = (ushort)result;
            long accumulator = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (accumulator != (int)accumulator ? 16 : 0) |
                (((result ^ (result << 1)) & 0x8000) == 0 ? 32 : 0));
            return 0;
        }

        // XORC: change only AC.m; Z/S/TB use that word, AS uses all 40 bits.
        private static int _ASM_XORC(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            short result = (short)(cpu.R[30 + destination] ^ cpu.R[30 + op.Reg1]);
            cpu.R[30 + destination] = (ushort)result;
            long accumulator = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (accumulator != (int)accumulator ? 16 : 0) |
                (((result ^ (result << 1)) & 0x8000) == 0 ? 32 : 0));
            return 0;
        }

        // NOT: change only AC.m; Z/S/TB use that word, AS uses all 40 bits.
        private static int _ASM_NOT(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            short result = (short)(~cpu.R[30 + destination]);
            cpu.R[30 + destination] = (ushort)result;
            long accumulator = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (accumulator != (int)accumulator ? 16 : 0) |
                (((result ^ (result << 1)) & 0x8000) == 0 ? 32 : 0));
            return 0;
        }

        // LSL: shift the 40-bit accumulator; clear carry and current overflow.
        private static int _ASM_LSL(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long left = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            long result = ((left << op.Immediate) << 24) >> 24;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // ASL: shift the 40-bit accumulator; clear carry and current overflow.
        private static int _ASM_ASL(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long left = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            long result = ((left << op.Immediate) << 24) >> 24;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // LSR: shift the 40-bit accumulator; clear carry and current overflow.
        private static int _ASM_LSR(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long left = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            long result = (((left & 0xFFFFFFFFFFL) >> op.Immediate) << 24) >> 24;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // ASR: shift the 40-bit accumulator; clear carry and current overflow.
        private static int _ASM_ASR(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long left = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            long result = ((left >> op.Immediate) << 24) >> 24;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // LSL16: shift the 40-bit accumulator; clear carry and current overflow.
        private static int _ASM_LSL16(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long left = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            long result = ((left << 16) << 24) >> 24;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // LSR16: shift the 40-bit accumulator; clear carry and current overflow.
        private static int _ASM_LSR16(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long left = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            long result = (((left & 0xFFFFFFFFFFL) >> 16) << 24) >> 24;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // ASR16: shift the 40-bit accumulator; clear carry and current overflow.
        private static int _ASM_ASR16(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long left = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            long result = ((left >> 16) << 24) >> 24;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // Register-controlled shifts and the multiplier's product operations.
        // Product writes below keep its numeric 40-bit result in PRODH/M/L.
        // PRODM2 remains readable and participates in every product read.
        // LSRN: signed seven-bit count; encodings 0 and 0x40 both select no shift.
        private static int _ASM_LSRN(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long left = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            int count = cpu.R[op.Reg1] & 63;
            if (count != 0) count -= cpu.R[op.Reg1] & 64;
            left &= 0xFFFFFFFFFFL;
            long result = count < 0 ? left << -count : left >> count;
            result = (result << 24) >> 24;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // ASRN: signed seven-bit count; encodings 0 and 0x40 both select no shift.
        private static int _ASM_ASRN(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long left = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            int count = cpu.R[op.Reg1] & 63;
            if (count != 0) count -= cpu.R[op.Reg1] & 64;
            long result = count < 0 ? left << -count : left >> count;
            result = (result << 24) >> 24;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // LSRNR: signed seven-bit count; encodings 0 and 0x40 both select no shift.
        private static int _ASM_LSRNR(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long left = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            int count = cpu.R[op.Reg1] & 63;
            if (count != 0) count -= cpu.R[op.Reg1] & 64;
            left &= 0xFFFFFFFFFFL;
            long result = count < 0 ? left >> -count : left << count;
            result = (result << 24) >> 24;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // ASRNR: signed seven-bit count; encodings 0 and 0x40 both select no shift.
        private static int _ASM_ASRNR(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long left = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            int count = cpu.R[op.Reg1] & 63;
            if (count != 0) count -= cpu.R[op.Reg1] & 64;
            long result = count < 0 ? left >> -count : left << count;
            result = (result << 24) >> 24;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // LSRNRX: signed seven-bit count; encodings 0 and 0x40 both select no shift.
        private static int _ASM_LSRNRX(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long left = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            int count = cpu.R[op.Reg1] & 63;
            if (count != 0) count -= cpu.R[op.Reg1] & 64;
            left &= 0xFFFFFFFFFFL;
            long result = count < 0 ? left >> -count : left << count;
            result = (result << 24) >> 24;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // ASRNRX: signed seven-bit count; encodings 0 and 0x40 both select no shift.
        private static int _ASM_ASRNRX(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long left = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            int count = cpu.R[op.Reg1] & 63;
            if (count != 0) count -= cpu.R[op.Reg1] & 64;
            long result = count < 0 ? left >> -count : left << count;
            result = (result << 24) >> 24;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // ADDP: combine the accumulator with the previous 40-bit product.
        private static int _ASM_ADDP(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long left = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            long product = ((long)(sbyte)cpu.R[22] << 32) +
                ((long)(cpu.R[21] + cpu.R[23]) << 16) + cpu.R[20];
            product = (product << 24) >> 24;
            long result = ((left + product) << 24) >> 24;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                ((ulong)left > (ulong)result ? 1 : 0) |
                (((left ^ result) & (product ^ result)) < 0 ? 0x82 : 0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // SUBP: combine the accumulator with the previous 40-bit product.
        private static int _ASM_SUBP(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long left = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            long product = ((long)(sbyte)cpu.R[22] << 32) +
                ((long)(cpu.R[21] + cpu.R[23]) << 16) + cpu.R[20];
            product = (product << 24) >> 24;
            long result = ((left - product) << 24) >> 24;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                ((ulong)left >= (ulong)result ? 1 : 0) |
                (((left ^ product) & (left ^ result)) < 0 ? 0x82 : 0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // MOVP: read the combined product words.
        private static int _ASM_MOVP(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long product = ((long)(sbyte)cpu.R[22] << 32) +
                ((long)(cpu.R[21] + cpu.R[23]) << 16) + cpu.R[20];
            product = (product << 24) >> 24;
            long result = product;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // MOVNP: read the combined product words.
        private static int _ASM_MOVNP(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long product = ((long)(sbyte)cpu.R[22] << 32) +
                ((long)(cpu.R[21] + cpu.R[23]) << 16) + cpu.R[20];
            product = (product << 24) >> 24;
            long result = ((-product) << 24) >> 24;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // MOVPZ: read the combined product words, rounded to an even middle word.
        private static int _ASM_MOVPZ(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long product = ((long)(sbyte)cpu.R[22] << 32) +
                ((long)(cpu.R[21] + cpu.R[23]) << 16) + cpu.R[20];
            product = (product << 24) >> 24;
            long result = (product + 0x7FFF + ((product >> 16) & 1)) & ~0xFFFFL;
            result = (result << 24) >> 24;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // TSTPROD: read the combined product words.
        private static int _ASM_TSTPROD(DSP cpu, ref ICacheEntry op)
        {
            long product = ((long)(sbyte)cpu.R[22] << 32) +
                ((long)(cpu.R[21] + cpu.R[23]) << 16) + cpu.R[20];
            product = (product << 24) >> 24;
            long result = product;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // ADDPAXZ: add AX.h to the rounded product; preserve sticky overflow.
        private static int _ASM_ADDPAXZ(DSP cpu, ref ICacheEntry op)
        {
            int destination = (int)op.Reg0;
            long product = ((long)(sbyte)cpu.R[22] << 32) +
                ((long)(cpu.R[21] + cpu.R[23]) << 16) + cpu.R[20];
            product = (product << 24) >> 24;
            long auxiliary = (long)(short)cpu.R[26 + op.Reg1] << 16;
            long rounded = (product + 0x7FFF + ((product >> 16) & 1)) & ~0xFFFFL;
            long result = ((rounded + auxiliary) << 24) >> 24;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                ((ulong)product > (ulong)result ? 1 : 0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // MUL: replace the product; AM=0 doubles the multiply.
        private static int _ASM_MUL(DSP cpu, ref ICacheEntry op)
        {
            long left = (short)cpu.R[op.Reg1];
            long right = (short)cpu.R[op.Reg2];
            long multiplied = left * right;
            if ((cpu.R[SR] & 0x2000) == 0) multiplied <<= 1;
            cpu.R[20] = (ushort)multiplied;
            cpu.R[21] = (ushort)(multiplied >> 16);
            cpu.R[22] = (ushort)((multiplied >> 32) & 255);
            cpu.R[23] = 0;
            return 0;
        }

        // MULAXH: replace the product; AM=0 doubles the multiply.
        private static int _ASM_MULAXH(DSP cpu, ref ICacheEntry op)
        {
            long left = (short)cpu.R[op.Reg1];
            long right = (short)cpu.R[op.Reg2];
            long multiplied = left * right;
            if ((cpu.R[SR] & 0x2000) == 0) multiplied <<= 1;
            cpu.R[20] = (ushort)multiplied;
            cpu.R[21] = (ushort)(multiplied >> 16);
            cpu.R[22] = (ushort)((multiplied >> 32) & 255);
            cpu.R[23] = 0;
            return 0;
        }

        // MULC: replace the product; AM=0 doubles the multiply.
        private static int _ASM_MULC(DSP cpu, ref ICacheEntry op)
        {
            long left = (short)cpu.R[op.Reg1];
            long right = (short)cpu.R[op.Reg2];
            long multiplied = left * right;
            if ((cpu.R[SR] & 0x2000) == 0) multiplied <<= 1;
            cpu.R[20] = (ushort)multiplied;
            cpu.R[21] = (ushort)(multiplied >> 16);
            cpu.R[22] = (ushort)((multiplied >> 32) & 255);
            cpu.R[23] = 0;
            return 0;
        }

        // MULX: replace the product; AM=0 doubles the multiply.
        private static int _ASM_MULX(DSP cpu, ref ICacheEntry op)
        {
            long left = (cpu.R[SR] & 0x8000) != 0 && (op.Flags & 1) != 0
                ? cpu.R[op.Reg1] : (short)cpu.R[op.Reg1];
            long right = (cpu.R[SR] & 0x8000) != 0 && (op.Flags & 2) != 0
                ? cpu.R[op.Reg2] : (short)cpu.R[op.Reg2];
            long multiplied = left * right;
            if ((cpu.R[SR] & 0x2000) == 0) multiplied <<= 1;
            cpu.R[20] = (ushort)multiplied;
            cpu.R[21] = (ushort)(multiplied >> 16);
            cpu.R[22] = (ushort)((multiplied >> 32) & 255);
            cpu.R[23] = 0;
            return 0;
        }

        // MADD: accumulate a signed multiply in the product; AM=0 doubles the multiply.
        private static int _ASM_MADD(DSP cpu, ref ICacheEntry op)
        {
            long product = ((long)(sbyte)cpu.R[22] << 32) +
                ((long)(cpu.R[21] + cpu.R[23]) << 16) + cpu.R[20];
            product = (product << 24) >> 24;
            long left = (short)cpu.R[op.Reg1];
            long right = (short)cpu.R[op.Reg2];
            long multiplied = left * right;
            if ((cpu.R[SR] & 0x2000) == 0) multiplied <<= 1;
            multiplied = product + multiplied;
            cpu.R[20] = (ushort)multiplied;
            cpu.R[21] = (ushort)(multiplied >> 16);
            cpu.R[22] = (ushort)((multiplied >> 32) & 255);
            cpu.R[23] = 0;
            return 0;
        }

        // MADDC: accumulate a signed multiply in the product; AM=0 doubles the multiply.
        private static int _ASM_MADDC(DSP cpu, ref ICacheEntry op)
        {
            long product = ((long)(sbyte)cpu.R[22] << 32) +
                ((long)(cpu.R[21] + cpu.R[23]) << 16) + cpu.R[20];
            product = (product << 24) >> 24;
            long left = (short)cpu.R[op.Reg1];
            long right = (short)cpu.R[op.Reg2];
            long multiplied = left * right;
            if ((cpu.R[SR] & 0x2000) == 0) multiplied <<= 1;
            multiplied = product + multiplied;
            cpu.R[20] = (ushort)multiplied;
            cpu.R[21] = (ushort)(multiplied >> 16);
            cpu.R[22] = (ushort)((multiplied >> 32) & 255);
            cpu.R[23] = 0;
            return 0;
        }

        // MADDX: accumulate a signed multiply in the product; AM=0 doubles the multiply.
        private static int _ASM_MADDX(DSP cpu, ref ICacheEntry op)
        {
            long product = ((long)(sbyte)cpu.R[22] << 32) +
                ((long)(cpu.R[21] + cpu.R[23]) << 16) + cpu.R[20];
            product = (product << 24) >> 24;
            long left = (short)cpu.R[op.Reg1];
            long right = (short)cpu.R[op.Reg2];
            long multiplied = left * right;
            if ((cpu.R[SR] & 0x2000) == 0) multiplied <<= 1;
            multiplied = product + multiplied;
            cpu.R[20] = (ushort)multiplied;
            cpu.R[21] = (ushort)(multiplied >> 16);
            cpu.R[22] = (ushort)((multiplied >> 32) & 255);
            cpu.R[23] = 0;
            return 0;
        }

        // MSUB: accumulate a signed multiply in the product; AM=0 doubles the multiply.
        private static int _ASM_MSUB(DSP cpu, ref ICacheEntry op)
        {
            long product = ((long)(sbyte)cpu.R[22] << 32) +
                ((long)(cpu.R[21] + cpu.R[23]) << 16) + cpu.R[20];
            product = (product << 24) >> 24;
            long left = (short)cpu.R[op.Reg1];
            long right = (short)cpu.R[op.Reg2];
            long multiplied = left * right;
            if ((cpu.R[SR] & 0x2000) == 0) multiplied <<= 1;
            multiplied = product - multiplied;
            cpu.R[20] = (ushort)multiplied;
            cpu.R[21] = (ushort)(multiplied >> 16);
            cpu.R[22] = (ushort)((multiplied >> 32) & 255);
            cpu.R[23] = 0;
            return 0;
        }

        // MSUBC: accumulate a signed multiply in the product; AM=0 doubles the multiply.
        private static int _ASM_MSUBC(DSP cpu, ref ICacheEntry op)
        {
            long product = ((long)(sbyte)cpu.R[22] << 32) +
                ((long)(cpu.R[21] + cpu.R[23]) << 16) + cpu.R[20];
            product = (product << 24) >> 24;
            long left = (short)cpu.R[op.Reg1];
            long right = (short)cpu.R[op.Reg2];
            long multiplied = left * right;
            if ((cpu.R[SR] & 0x2000) == 0) multiplied <<= 1;
            multiplied = product - multiplied;
            cpu.R[20] = (ushort)multiplied;
            cpu.R[21] = (ushort)(multiplied >> 16);
            cpu.R[22] = (ushort)((multiplied >> 32) & 255);
            cpu.R[23] = 0;
            return 0;
        }

        // MSUBX: accumulate a signed multiply in the product; AM=0 doubles the multiply.
        private static int _ASM_MSUBX(DSP cpu, ref ICacheEntry op)
        {
            long product = ((long)(sbyte)cpu.R[22] << 32) +
                ((long)(cpu.R[21] + cpu.R[23]) << 16) + cpu.R[20];
            product = (product << 24) >> 24;
            long left = (short)cpu.R[op.Reg1];
            long right = (short)cpu.R[op.Reg2];
            long multiplied = left * right;
            if ((cpu.R[SR] & 0x2000) == 0) multiplied <<= 1;
            multiplied = product - multiplied;
            cpu.R[20] = (ushort)multiplied;
            cpu.R[21] = (ushort)(multiplied >> 16);
            cpu.R[22] = (ushort)((multiplied >> 32) & 255);
            cpu.R[23] = 0;
            return 0;
        }

        // MULAC: consume the old product before replacing it; AM=0 doubles the multiply.
        private static int _ASM_MULAC(DSP cpu, ref ICacheEntry op)
        {
            long product = ((long)(sbyte)cpu.R[22] << 32) +
                ((long)(cpu.R[21] + cpu.R[23]) << 16) + cpu.R[20];
            product = (product << 24) >> 24;
            int destination = (int)op.Reg0;
            long accumulator = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            long result = ((accumulator + product) << 24) >> 24;
            long left = (short)cpu.R[op.Reg1];
            long right = (short)cpu.R[op.Reg2];
            long multiplied = left * right;
            if ((cpu.R[SR] & 0x2000) == 0) multiplied <<= 1;
            cpu.R[20] = (ushort)multiplied;
            cpu.R[21] = (ushort)(multiplied >> 16);
            cpu.R[22] = (ushort)((multiplied >> 32) & 255);
            cpu.R[23] = 0;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // MULMV: consume the old product before replacing it; AM=0 doubles the multiply.
        private static int _ASM_MULMV(DSP cpu, ref ICacheEntry op)
        {
            long product = ((long)(sbyte)cpu.R[22] << 32) +
                ((long)(cpu.R[21] + cpu.R[23]) << 16) + cpu.R[20];
            product = (product << 24) >> 24;
            int destination = (int)op.Reg0;
            long result = product;
            long left = (short)cpu.R[op.Reg1];
            long right = (short)cpu.R[op.Reg2];
            long multiplied = left * right;
            if ((cpu.R[SR] & 0x2000) == 0) multiplied <<= 1;
            cpu.R[20] = (ushort)multiplied;
            cpu.R[21] = (ushort)(multiplied >> 16);
            cpu.R[22] = (ushort)((multiplied >> 32) & 255);
            cpu.R[23] = 0;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // MULMVZ: consume the old product before replacing it; AM=0 doubles the multiply.
        private static int _ASM_MULMVZ(DSP cpu, ref ICacheEntry op)
        {
            long product = ((long)(sbyte)cpu.R[22] << 32) +
                ((long)(cpu.R[21] + cpu.R[23]) << 16) + cpu.R[20];
            product = (product << 24) >> 24;
            int destination = (int)op.Reg0;
            long result = (product + 0x7FFF + ((product >> 16) & 1)) & ~0xFFFFL;
            result = (result << 24) >> 24;
            long left = (short)cpu.R[op.Reg1];
            long right = (short)cpu.R[op.Reg2];
            long multiplied = left * right;
            if ((cpu.R[SR] & 0x2000) == 0) multiplied <<= 1;
            cpu.R[20] = (ushort)multiplied;
            cpu.R[21] = (ushort)(multiplied >> 16);
            cpu.R[22] = (ushort)((multiplied >> 32) & 255);
            cpu.R[23] = 0;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // MULXAC: consume the old product before replacing it; AM=0 doubles the multiply.
        private static int _ASM_MULXAC(DSP cpu, ref ICacheEntry op)
        {
            long product = ((long)(sbyte)cpu.R[22] << 32) +
                ((long)(cpu.R[21] + cpu.R[23]) << 16) + cpu.R[20];
            product = (product << 24) >> 24;
            int destination = (int)op.Reg0;
            long accumulator = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            long result = ((accumulator + product) << 24) >> 24;
            long left = (cpu.R[SR] & 0x8000) != 0 && (op.Flags & 1) != 0
                ? cpu.R[op.Reg1] : (short)cpu.R[op.Reg1];
            long right = (cpu.R[SR] & 0x8000) != 0 && (op.Flags & 2) != 0
                ? cpu.R[op.Reg2] : (short)cpu.R[op.Reg2];
            long multiplied = left * right;
            if ((cpu.R[SR] & 0x2000) == 0) multiplied <<= 1;
            cpu.R[20] = (ushort)multiplied;
            cpu.R[21] = (ushort)(multiplied >> 16);
            cpu.R[22] = (ushort)((multiplied >> 32) & 255);
            cpu.R[23] = 0;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // MULXMV: consume the old product before replacing it; AM=0 doubles the multiply.
        private static int _ASM_MULXMV(DSP cpu, ref ICacheEntry op)
        {
            long product = ((long)(sbyte)cpu.R[22] << 32) +
                ((long)(cpu.R[21] + cpu.R[23]) << 16) + cpu.R[20];
            product = (product << 24) >> 24;
            int destination = (int)op.Reg0;
            long result = product;
            long left = (cpu.R[SR] & 0x8000) != 0 && (op.Flags & 1) != 0
                ? cpu.R[op.Reg1] : (short)cpu.R[op.Reg1];
            long right = (cpu.R[SR] & 0x8000) != 0 && (op.Flags & 2) != 0
                ? cpu.R[op.Reg2] : (short)cpu.R[op.Reg2];
            long multiplied = left * right;
            if ((cpu.R[SR] & 0x2000) == 0) multiplied <<= 1;
            cpu.R[20] = (ushort)multiplied;
            cpu.R[21] = (ushort)(multiplied >> 16);
            cpu.R[22] = (ushort)((multiplied >> 32) & 255);
            cpu.R[23] = 0;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // MULXMVZ: consume the old product before replacing it; AM=0 doubles the multiply.
        private static int _ASM_MULXMVZ(DSP cpu, ref ICacheEntry op)
        {
            long product = ((long)(sbyte)cpu.R[22] << 32) +
                ((long)(cpu.R[21] + cpu.R[23]) << 16) + cpu.R[20];
            product = (product << 24) >> 24;
            int destination = (int)op.Reg0;
            long result = (product + 0x7FFF + ((product >> 16) & 1)) & ~0xFFFFL;
            result = (result << 24) >> 24;
            long left = (cpu.R[SR] & 0x8000) != 0 && (op.Flags & 1) != 0
                ? cpu.R[op.Reg1] : (short)cpu.R[op.Reg1];
            long right = (cpu.R[SR] & 0x8000) != 0 && (op.Flags & 2) != 0
                ? cpu.R[op.Reg2] : (short)cpu.R[op.Reg2];
            long multiplied = left * right;
            if ((cpu.R[SR] & 0x2000) == 0) multiplied <<= 1;
            cpu.R[20] = (ushort)multiplied;
            cpu.R[21] = (ushort)(multiplied >> 16);
            cpu.R[22] = (ushort)((multiplied >> 32) & 255);
            cpu.R[23] = 0;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // MULCAC: consume the old product before replacing it; AM=0 doubles the multiply.
        private static int _ASM_MULCAC(DSP cpu, ref ICacheEntry op)
        {
            long product = ((long)(sbyte)cpu.R[22] << 32) +
                ((long)(cpu.R[21] + cpu.R[23]) << 16) + cpu.R[20];
            product = (product << 24) >> 24;
            int destination = (int)op.Reg0;
            long accumulator = ((long)(sbyte)cpu.R[16 + destination] << 32) |
                ((long)cpu.R[30 + destination] << 16) | cpu.R[28 + destination];
            long result = ((accumulator + product) << 24) >> 24;
            long left = (short)cpu.R[op.Reg1];
            long right = (short)cpu.R[op.Reg2];
            long multiplied = left * right;
            if ((cpu.R[SR] & 0x2000) == 0) multiplied <<= 1;
            cpu.R[20] = (ushort)multiplied;
            cpu.R[21] = (ushort)(multiplied >> 16);
            cpu.R[22] = (ushort)((multiplied >> 32) & 255);
            cpu.R[23] = 0;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // MULCMV: consume the old product before replacing it; AM=0 doubles the multiply.
        private static int _ASM_MULCMV(DSP cpu, ref ICacheEntry op)
        {
            long product = ((long)(sbyte)cpu.R[22] << 32) +
                ((long)(cpu.R[21] + cpu.R[23]) << 16) + cpu.R[20];
            product = (product << 24) >> 24;
            int destination = (int)op.Reg0;
            long result = product;
            long left = (short)cpu.R[op.Reg1];
            long right = (short)cpu.R[op.Reg2];
            long multiplied = left * right;
            if ((cpu.R[SR] & 0x2000) == 0) multiplied <<= 1;
            cpu.R[20] = (ushort)multiplied;
            cpu.R[21] = (ushort)(multiplied >> 16);
            cpu.R[22] = (ushort)((multiplied >> 32) & 255);
            cpu.R[23] = 0;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }

        // MULCMVZ: consume the old product before replacing it; AM=0 doubles the multiply.
        private static int _ASM_MULCMVZ(DSP cpu, ref ICacheEntry op)
        {
            long product = ((long)(sbyte)cpu.R[22] << 32) +
                ((long)(cpu.R[21] + cpu.R[23]) << 16) + cpu.R[20];
            product = (product << 24) >> 24;
            int destination = (int)op.Reg0;
            long result = (product + 0x7FFF + ((product >> 16) & 1)) & ~0xFFFFL;
            result = (result << 24) >> 24;
            long left = (short)cpu.R[op.Reg1];
            long right = (short)cpu.R[op.Reg2];
            long multiplied = left * right;
            if ((cpu.R[SR] & 0x2000) == 0) multiplied <<= 1;
            cpu.R[20] = (ushort)multiplied;
            cpu.R[21] = (ushort)(multiplied >> 16);
            cpu.R[22] = (ushort)((multiplied >> 32) & 255);
            cpu.R[23] = 0;
            cpu.R[16 + destination] = unchecked((ushort)(sbyte)(result >> 32));
            cpu.R[30 + destination] = (ushort)(result >> 16);
            cpu.R[28 + destination] = (ushort)result;
            cpu.R[SR] = (ushort)((cpu.R[SR] & 0xFFC0) |
                (result == 0 ? 4 : 0) | (result < 0 ? 8 : 0) |
                (result != (int)result ? 16 : 0) | (((result ^ (result << 1)) & 0x80000000L) == 0 ? 32 : 0));
            return 0;
        }



    }
}
