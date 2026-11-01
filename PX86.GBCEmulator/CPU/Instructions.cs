namespace PX86.GBCEmulator.CPU
{
    public sealed unsafe partial class CPU
    {
        private static int _ASM_ADC(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            int first = cpu.GPr[A];
            int second = instruction.Form == 1 ? (int)instruction.Reg0
                : instruction.Reg0 == DATA ? cpu.bus.Read_CPU(cpu.HL) : cpu.GPr[instruction.Reg0];
            int carry = (cpu.GPr[F] & Carry) >> 4;
            int result = first + second + carry;
            cpu.GPr[F] = (byte)((((byte)result == 0) ? Zero : 0)
                | 0
                | ((first & 15) + (second & 15) + carry > 15 ? HalfCarry : 0)
                | (result > 255 ? Carry : 0));
            cpu.GPr[A] = (byte)result;
            return 0;
        }

        private static int _ASM_ADD(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            if (instruction.Form == 0)
            {
                int first = cpu.HL;
                int second = instruction.Reg0 switch
                {
                    0 => cpu.BC,
                    1 => cpu.DE,
                    2 => cpu.HL,
                    _ => cpu.SP
                };
                int result = first + second;
                cpu.HL = (ushort)result;
                cpu.GPr[F] = (byte)((cpu.GPr[F] & Zero)
                    | ((first & 0xFFF) + (second & 0xFFF) > 0xFFF ? HalfCarry : 0)
                    | (result > 0xFFFF ? Carry : 0));
                cpu.bus.Advance(4);
            }
            else if (instruction.Form == 3)
            {
                int offset = (byte)instruction.Reg0;
                int first = cpu.SP;
                cpu.SP = (ushort)(first + (sbyte)offset);
                cpu.GPr[F] = (byte)(((first & 15) + (offset & 15) > 15 ? HalfCarry : 0)
                    | ((first & 255) + offset > 255 ? Carry : 0));
                cpu.bus.Advance(8);
            }
            else
            {
                int first = cpu.GPr[A];
                int second = instruction.Form == 2 ? (int)instruction.Reg0
                    : instruction.Reg0 == DATA ? cpu.bus.Read_CPU(cpu.HL) : cpu.GPr[instruction.Reg0];
                int result = first + second;
                cpu.GPr[A] = (byte)result;
                cpu.GPr[F] = (byte)(((byte)result == 0 ? Zero : 0)
                    | ((first & 15) + (second & 15) > 15 ? HalfCarry : 0)
                    | (result > 255 ? Carry : 0));
            }
            return 0;
        }

        private static int _ASM_AND(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            int first = cpu.GPr[A];
            int second = instruction.Form == 1 ? (int)instruction.Reg0
                : instruction.Reg0 == DATA ? cpu.bus.Read_CPU(cpu.HL) : cpu.GPr[instruction.Reg0];
            byte result = (byte)(first & second);
            cpu.GPr[A] = result;
            cpu.GPr[F] = (byte)((result == 0 ? Zero : 0) | HalfCarry);
            return 0;
        }

        private static int _ASM_BIT(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            int value = instruction.Reg1 == DATA ? cpu.bus.Read_CPU(cpu.HL) : cpu.GPr[instruction.Reg1];
            int mask = 1 << (int)instruction.Reg0;
            cpu.GPr[F] = (byte)((cpu.GPr[F] & Carry) | HalfCarry | ((value & mask) == 0 ? Zero : 0));
            return 0;
        }

        private static int _ASM_CALL(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            uint target = instruction.Reg0;
            if (instruction.Form == 0)
            {
                bool taken = instruction.Reg0 switch
                {
                    0 => (cpu.GPr[F] & Zero) == 0,
                    1 => (cpu.GPr[F] & Zero) != 0,
                    2 => (cpu.GPr[F] & Carry) == 0,
                    _ => (cpu.GPr[F] & Carry) != 0
                };
                if (!taken)
                    return 0;
                target = instruction.Reg1;
            }
            cpu.bus.Advance(4);
            cpu.bus.Write_CPU(--cpu.SP, (byte)(cpu.runState->Address >> 8));
            cpu.bus.Write_CPU(--cpu.SP, (byte)cpu.runState->Address);
            cpu.runState->Address = (ushort)target;
            return 0;
        }

        private static int _ASM_CCF(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            cpu.GPr[F] = (byte)((cpu.GPr[F] & (Zero | Carry)) ^ Carry);
            return 0;
        }

        private static int _ASM_CP(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            int first = cpu.GPr[A];
            int second = instruction.Form == 1 ? (int)instruction.Reg0
                : instruction.Reg0 == DATA ? cpu.bus.Read_CPU(cpu.HL) : cpu.GPr[instruction.Reg0];
            int carry = 0;
            int result = first - second - carry;
            cpu.GPr[F] = (byte)((((byte)result == 0) ? Zero : 0)
                | Subtract
                | ((first & 15) < (second & 15) + carry ? HalfCarry : 0)
                | (result < 0 ? Carry : 0));
            return 0;
        }

        private static int _ASM_CPL(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            cpu.GPr[A] ^= 0xFF;
            cpu.GPr[F] |= Subtract | HalfCarry;
            return 0;
        }

        private static int _ASM_DAA(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            int value = cpu.GPr[A];
            int correction = 0;
            bool carry = (cpu.GPr[F] & Carry) != 0;
            if ((cpu.GPr[F] & Subtract) == 0)
            {
                if (carry || value > 0x99)
                {
                    correction |= 0x60;
                    carry = true;
                }
                if ((cpu.GPr[F] & HalfCarry) != 0 || (value & 15) > 9)
                    correction |= 6;
                value += correction;
            }
            else
            {
                if (carry)
                    correction |= 0x60;
                if ((cpu.GPr[F] & HalfCarry) != 0)
                    correction |= 6;
                value -= correction;
            }
            cpu.GPr[A] = (byte)value;
            cpu.GPr[F] = (byte)((cpu.GPr[F] & Subtract)
                | (cpu.GPr[A] == 0 ? Zero : 0) | (carry ? Carry : 0));
            return 0;
        }

        private static int _ASM_DEC(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            if (instruction.Form == 1)
            {
                switch (instruction.Reg0)
                {
                    case 0: cpu.BC--; break;
                    case 1: cpu.DE--; break;
                    case 2: cpu.HL--; break;
                    case 3: cpu.SP--; break;
                }
                cpu.bus.Advance(4);
            }
            else
            {
                int before = instruction.Reg0 == DATA ? cpu.bus.Read_CPU(cpu.HL) : cpu.GPr[instruction.Reg0];
                byte result = (byte)(before - 1);
                cpu.GPr[F] = (byte)((cpu.GPr[F] & Carry) | (result == 0 ? Zero : 0)
                    | ((before & 15) == 0 ? HalfCarry : 0) | Subtract);
                if (instruction.Reg0 == DATA)
                    cpu.bus.Write_CPU(cpu.HL, result);
                else
                    cpu.GPr[instruction.Reg0] = result;
            }
            return 0;
        }

        private static int _ASM_DI(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            cpu.IME = false;
            cpu.enableDelay = 0;
            return 0;
        }

        private static int _ASM_EI(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            if (!cpu.IME && cpu.enableDelay == 0)
                cpu.enableDelay = 2;
            return 0;
        }

        private static int _ASM_HALT(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            if (!cpu.IME && (cpu.bus.InterruptEnable & cpu.bus.InterruptFlags & 31) != 0)
                cpu.HaltBug = true;
            else
                cpu.Halted = true;
            return 0;
        }

        private static int _ASM_INC(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            if (instruction.Form == 0)
            {
                switch (instruction.Reg0)
                {
                    case 0: cpu.BC++; break;
                    case 1: cpu.DE++; break;
                    case 2: cpu.HL++; break;
                    case 3: cpu.SP++; break;
                }
                cpu.bus.Advance(4);
            }
            else
            {
                int before = instruction.Reg0 == DATA ? cpu.bus.Read_CPU(cpu.HL) : cpu.GPr[instruction.Reg0];
                byte result = (byte)(before + 1);
                cpu.GPr[F] = (byte)((cpu.GPr[F] & Carry) | (result == 0 ? Zero : 0)
                    | ((before & 15) == 15 ? HalfCarry : 0));
                if (instruction.Reg0 == DATA)
                    cpu.bus.Write_CPU(cpu.HL, result);
                else
                    cpu.GPr[instruction.Reg0] = result;
            }
            return 0;
        }

        private static int _ASM_JP(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            if (instruction.Form == 2)
            {
                cpu.runState->Address = cpu.HL;
                return 0;
            }
            uint target = instruction.Reg0;
            if (instruction.Form == 0)
            {
                bool taken = instruction.Reg0 switch
                {
                    0 => (cpu.GPr[F] & Zero) == 0,
                    1 => (cpu.GPr[F] & Zero) != 0,
                    2 => (cpu.GPr[F] & Carry) == 0,
                    _ => (cpu.GPr[F] & Carry) != 0
                };
                if (!taken)
                    return 0;
                target = instruction.Reg1;
            }
            cpu.bus.Advance(4);
            cpu.runState->Address = (ushort)target;
            return 0;
        }

        private static int _ASM_JR(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            uint target = instruction.Reg0;
            if (instruction.Form == 1)
            {
                bool taken = instruction.Reg0 switch
                {
                    0 => (cpu.GPr[F] & Zero) == 0,
                    1 => (cpu.GPr[F] & Zero) != 0,
                    2 => (cpu.GPr[F] & Carry) == 0,
                    _ => (cpu.GPr[F] & Carry) != 0
                };
                if (!taken)
                    return 0;
                target = instruction.Reg1;
            }
            cpu.bus.Advance(4);
            cpu.runState->Address = (ushort)(cpu.runState->Address + (sbyte)target);
            return 0;
        }

        private static int _ASM_LD(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            switch (instruction.Form)
            {
                case 0: // LD rr,d16
                    switch (instruction.Reg0)
                    {
                        case 0: cpu.BC = (ushort)instruction.Reg1; break;
                        case 1: cpu.DE = (ushort)instruction.Reg1; break;
                        case 2: cpu.HL = (ushort)instruction.Reg1; break;
                        case 3: cpu.SP = (ushort)instruction.Reg1; break;
                    }
                    break;
                case 1:
                    cpu.bus.Write_CPU(cpu.BC, cpu.GPr[A]);
                    break;
                case 2:
                    if (instruction.Reg0 == DATA)
                        cpu.bus.Write_CPU(cpu.HL, (byte)instruction.Reg1);
                    else
                        cpu.GPr[instruction.Reg0] = (byte)instruction.Reg1;
                    break;
                case 3:
                    cpu.bus.Write_CPU((ushort)instruction.Reg0, (byte)cpu.SP);
                    cpu.bus.Write_CPU((ushort)(instruction.Reg0 + 1), (byte)(cpu.SP >> 8));
                    break;
                case 4:
                    cpu.GPr[A] = cpu.bus.Read_CPU(cpu.BC);
                    break;
                case 5:
                    cpu.bus.Write_CPU(cpu.DE, cpu.GPr[A]);
                    break;
                case 6:
                    cpu.GPr[A] = cpu.bus.Read_CPU(cpu.DE);
                    break;
                case 7:
                    cpu.bus.Write_CPU(cpu.HL++, cpu.GPr[A]);
                    break;
                case 8:
                    cpu.GPr[A] = cpu.bus.Read_CPU(cpu.HL++);
                    break;
                case 9:
                    cpu.bus.Write_CPU(cpu.HL--, cpu.GPr[A]);
                    break;
                case 10:
                    cpu.GPr[A] = cpu.bus.Read_CPU(cpu.HL--);
                    break;
                case 11:
                    byte value = instruction.Reg1 == DATA ? cpu.bus.Read_CPU(cpu.HL) : cpu.GPr[instruction.Reg1];
                    if (instruction.Reg0 == DATA)
                        cpu.bus.Write_CPU(cpu.HL, value);
                    else
                        cpu.GPr[instruction.Reg0] = value;
                    break;
                case 12:
                    cpu.bus.Write_CPU((ushort)instruction.Reg0, cpu.GPr[A]);
                    break;
                case 13:
                    int offset = (byte)instruction.Reg0;
                    int first = cpu.SP;
                    cpu.HL = (ushort)(first + (sbyte)offset);
                    cpu.GPr[F] = (byte)(((first & 15) + (offset & 15) > 15 ? HalfCarry : 0)
                        | ((first & 255) + offset > 255 ? Carry : 0));
                    cpu.bus.Advance(4);
                    break;
                case 14:
                    cpu.SP = cpu.HL;
                    cpu.bus.Advance(4);
                    break;
                case 15:
                    cpu.GPr[A] = cpu.bus.Read_CPU((ushort)instruction.Reg0);
                    break;
            }
            return 0;
        }

        private static int _ASM_LDH(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            ushort address = (ushort)(0xFF00 | ((instruction.Form & 1) != 0 ? cpu.GPr[C] : instruction.Reg0));
            if (instruction.Form < 2)
                cpu.bus.Write_CPU(address, cpu.GPr[A]);
            else
                cpu.GPr[A] = cpu.bus.Read_CPU(address);
            return 0;
        }

        private static int _ASM_NOP(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            
            return 0;
        }

        private static int _ASM_OR(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            int first = cpu.GPr[A];
            int second = instruction.Form == 1 ? (int)instruction.Reg0
                : instruction.Reg0 == DATA ? cpu.bus.Read_CPU(cpu.HL) : cpu.GPr[instruction.Reg0];
            byte result = (byte)(first | second);
            cpu.GPr[A] = result;
            cpu.GPr[F] = (byte)((result == 0 ? Zero : 0));
            return 0;
        }

        private static int _ASM_POP(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            int low = cpu.bus.Read_CPU(cpu.SP++);
            int high = cpu.bus.Read_CPU(cpu.SP++);
            ushort value = (ushort)(low | high << 8);
            switch (instruction.Reg0)
            {
                case 0: cpu.BC = value; break;
                case 1: cpu.DE = value; break;
                case 2: cpu.HL = value; break;
                case 3:
                    cpu.GPr[A] = (byte)high;
                    cpu.GPr[F] = (byte)(low & 0xF0);
                    break;
            }
            return 0;
        }

        private static int _ASM_PUSH(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            ushort value = instruction.Reg0 switch
            {
                0 => cpu.BC,
                1 => cpu.DE,
                2 => cpu.HL,
                _ => (ushort)(cpu.GPr[A] << 8 | cpu.GPr[F])
            };
            cpu.bus.Advance(4);
            cpu.bus.Write_CPU(--cpu.SP, (byte)(value >> 8));
            cpu.bus.Write_CPU(--cpu.SP, (byte)value);
            return 0;
        }

        private static int _ASM_RES(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            int value = instruction.Reg1 == DATA ? cpu.bus.Read_CPU(cpu.HL) : cpu.GPr[instruction.Reg1];
            int mask = 1 << (int)instruction.Reg0;
            byte result = (byte)(value & ~mask);
            if (instruction.Reg1 == DATA)
                cpu.bus.Write_CPU(cpu.HL, result);
            else
                cpu.GPr[instruction.Reg1] = result;
            return 0;
        }

        private static int _ASM_RET(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            if (instruction.Form == 0)
            {
                cpu.bus.Advance(4);
                bool taken = instruction.Reg0 switch
                {
                    0 => (cpu.GPr[F] & Zero) == 0,
                    1 => (cpu.GPr[F] & Zero) != 0,
                    2 => (cpu.GPr[F] & Carry) == 0,
                    _ => (cpu.GPr[F] & Carry) != 0
                };
                if (!taken)
                    return 0;
            }
            int low = cpu.bus.Read_CPU(cpu.SP++);
            int high = cpu.bus.Read_CPU(cpu.SP++);
            cpu.runState->Address = (ushort)(low | high << 8);
            cpu.bus.Advance(4);
            return 0;
        }

        private static int _ASM_RETI(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            int low = cpu.bus.Read_CPU(cpu.SP++);
            int high = cpu.bus.Read_CPU(cpu.SP++);
            cpu.runState->Address = (ushort)(low | high << 8);
            cpu.IME = true;
            cpu.enableDelay = 0;
            cpu.bus.Advance(4);
            return 0;
        }

        private static int _ASM_RL(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            int value = instruction.Reg0 == DATA ? cpu.bus.Read_CPU(cpu.HL) : cpu.GPr[instruction.Reg0];
            byte result = (byte)((value << 1) | ((cpu.GPr[F] & Carry) >> 4));
            cpu.GPr[F] = (byte)((result == 0 ? Zero : 0) | ((value & 0x80) != 0 ? Carry : 0));
            if (instruction.Reg0 == DATA)
                cpu.bus.Write_CPU(cpu.HL, result);
            else
                cpu.GPr[instruction.Reg0] = result;
            return 0;
        }

        private static int _ASM_RLA(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            int value = cpu.GPr[A];
            cpu.GPr[A] = (byte)((value << 1) | ((cpu.GPr[F] & Carry) >> 4));
            cpu.GPr[F] = (byte)((value & 0x80) != 0 ? Carry : 0);
            return 0;
        }

        private static int _ASM_RLC(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            int value = instruction.Reg0 == DATA ? cpu.bus.Read_CPU(cpu.HL) : cpu.GPr[instruction.Reg0];
            byte result = (byte)((value << 1) | (value >> 7));
            cpu.GPr[F] = (byte)((result == 0 ? Zero : 0) | ((value & 0x80) != 0 ? Carry : 0));
            if (instruction.Reg0 == DATA)
                cpu.bus.Write_CPU(cpu.HL, result);
            else
                cpu.GPr[instruction.Reg0] = result;
            return 0;
        }

        private static int _ASM_RLCA(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            int value = cpu.GPr[A];
            cpu.GPr[A] = (byte)((value << 1) | (value >> 7));
            cpu.GPr[F] = (byte)((value & 0x80) != 0 ? Carry : 0);
            return 0;
        }

        private static int _ASM_RR(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            int value = instruction.Reg0 == DATA ? cpu.bus.Read_CPU(cpu.HL) : cpu.GPr[instruction.Reg0];
            byte result = (byte)((value >> 1) | ((cpu.GPr[F] & Carry) << 3));
            cpu.GPr[F] = (byte)((result == 0 ? Zero : 0) | ((value & 1) != 0 ? Carry : 0));
            if (instruction.Reg0 == DATA)
                cpu.bus.Write_CPU(cpu.HL, result);
            else
                cpu.GPr[instruction.Reg0] = result;
            return 0;
        }

        private static int _ASM_RRA(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            int value = cpu.GPr[A];
            cpu.GPr[A] = (byte)((value >> 1) | ((cpu.GPr[F] & Carry) << 3));
            cpu.GPr[F] = (byte)((value & 1) != 0 ? Carry : 0);
            return 0;
        }

        private static int _ASM_RRC(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            int value = instruction.Reg0 == DATA ? cpu.bus.Read_CPU(cpu.HL) : cpu.GPr[instruction.Reg0];
            byte result = (byte)((value >> 1) | (value << 7));
            cpu.GPr[F] = (byte)((result == 0 ? Zero : 0) | ((value & 1) != 0 ? Carry : 0));
            if (instruction.Reg0 == DATA)
                cpu.bus.Write_CPU(cpu.HL, result);
            else
                cpu.GPr[instruction.Reg0] = result;
            return 0;
        }

        private static int _ASM_RRCA(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            int value = cpu.GPr[A];
            cpu.GPr[A] = (byte)((value >> 1) | (value << 7));
            cpu.GPr[F] = (byte)((value & 1) != 0 ? Carry : 0);
            return 0;
        }

        private static int _ASM_RST(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            cpu.bus.Advance(4);
            cpu.bus.Write_CPU(--cpu.SP, (byte)(cpu.runState->Address >> 8));
            cpu.bus.Write_CPU(--cpu.SP, (byte)cpu.runState->Address);
            cpu.runState->Address = (ushort)(instruction.Reg0 * 8);
            return 0;
        }

        private static int _ASM_SBC(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            int first = cpu.GPr[A];
            int second = instruction.Form == 1 ? (int)instruction.Reg0
                : instruction.Reg0 == DATA ? cpu.bus.Read_CPU(cpu.HL) : cpu.GPr[instruction.Reg0];
            int carry = (cpu.GPr[F] & Carry) >> 4;
            int result = first - second - carry;
            cpu.GPr[F] = (byte)((((byte)result == 0) ? Zero : 0)
                | Subtract
                | ((first & 15) < (second & 15) + carry ? HalfCarry : 0)
                | (result < 0 ? Carry : 0));
            cpu.GPr[A] = (byte)result;
            return 0;
        }

        private static int _ASM_SCF(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            cpu.GPr[F] = (byte)((cpu.GPr[F] & Zero) | Carry);
            return 0;
        }

        private static int _ASM_SET(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            int value = instruction.Reg1 == DATA ? cpu.bus.Read_CPU(cpu.HL) : cpu.GPr[instruction.Reg1];
            int mask = 1 << (int)instruction.Reg0;
            byte result = (byte)(value | mask);
            if (instruction.Reg1 == DATA)
                cpu.bus.Write_CPU(cpu.HL, result);
            else
                cpu.GPr[instruction.Reg1] = result;
            return 0;
        }

        private static int _ASM_SLA(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            int value = instruction.Reg0 == DATA ? cpu.bus.Read_CPU(cpu.HL) : cpu.GPr[instruction.Reg0];
            byte result = (byte)(value << 1);
            cpu.GPr[F] = (byte)((result == 0 ? Zero : 0) | ((value & 0x80) != 0 ? Carry : 0));
            if (instruction.Reg0 == DATA)
                cpu.bus.Write_CPU(cpu.HL, result);
            else
                cpu.GPr[instruction.Reg0] = result;
            return 0;
        }

        private static int _ASM_SRA(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            int value = instruction.Reg0 == DATA ? cpu.bus.Read_CPU(cpu.HL) : cpu.GPr[instruction.Reg0];
            byte result = (byte)((value >> 1) | (value & 0x80));
            cpu.GPr[F] = (byte)((result == 0 ? Zero : 0) | ((value & 1) != 0 ? Carry : 0));
            if (instruction.Reg0 == DATA)
                cpu.bus.Write_CPU(cpu.HL, result);
            else
                cpu.GPr[instruction.Reg0] = result;
            return 0;
        }

        private static int _ASM_SRL(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            int value = instruction.Reg0 == DATA ? cpu.bus.Read_CPU(cpu.HL) : cpu.GPr[instruction.Reg0];
            byte result = (byte)(value >> 1);
            cpu.GPr[F] = (byte)((result == 0 ? Zero : 0) | ((value & 1) != 0 ? Carry : 0));
            if (instruction.Reg0 == DATA)
                cpu.bus.Write_CPU(cpu.HL, result);
            else
                cpu.GPr[instruction.Reg0] = result;
            return 0;
        }

        private static int _ASM_STOP(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            if (cpu.bus.ColorMode && (cpu.bus.Registers[0x4D] & 1) != 0)
            {
                cpu.bus.timers.WriteDIV();
                cpu.bus.DoubleSpeed = !cpu.bus.DoubleSpeed;
                cpu.bus.Registers[0x4D] = 0;
                cpu.bus.SpeedSwitchCycles = 8200;
                cpu.bus.SpeedSwitchPPUMode = cpu.bus.ppu.Mode;
            }
            else
            {
                cpu.bus.timers.WriteDIV();
                cpu.Stopped = true;
                cpu.bus.controllers.WakeRequested = false;
            }
            return 0;
        }

        private static int _ASM_SUB(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            int first = cpu.GPr[A];
            int second = instruction.Form == 1 ? (int)instruction.Reg0
                : instruction.Reg0 == DATA ? cpu.bus.Read_CPU(cpu.HL) : cpu.GPr[instruction.Reg0];
            int carry = 0;
            int result = first - second - carry;
            cpu.GPr[F] = (byte)((((byte)result == 0) ? Zero : 0)
                | Subtract
                | ((first & 15) < (second & 15) + carry ? HalfCarry : 0)
                | (result < 0 ? Carry : 0));
            cpu.GPr[A] = (byte)result;
            return 0;
        }

        private static int _ASM_SWAP(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            int value = instruction.Reg0 == DATA ? cpu.bus.Read_CPU(cpu.HL) : cpu.GPr[instruction.Reg0];
            byte result = (byte)((value << 4) | (value >> 4));
            cpu.GPr[F] = (byte)((result == 0 ? Zero : 0));
            if (instruction.Reg0 == DATA)
                cpu.bus.Write_CPU(cpu.HL, result);
            else
                cpu.GPr[instruction.Reg0] = result;
            return 0;
        }

        private static int _ASM_XOR(CPU cpu, ref SM83.ICacheEntry instruction)
        {
            int first = cpu.GPr[A];
            int second = instruction.Form == 1 ? (int)instruction.Reg0
                : instruction.Reg0 == DATA ? cpu.bus.Read_CPU(cpu.HL) : cpu.GPr[instruction.Reg0];
            byte result = (byte)(first ^ second);
            cpu.GPr[A] = result;
            cpu.GPr[F] = (byte)((result == 0 ? Zero : 0));
            return 0;
        }
    }
}
