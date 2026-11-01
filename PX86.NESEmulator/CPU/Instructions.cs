using PX86;

namespace PX86.NESEmulator.CPU
{
    public sealed unsafe partial class CPU
    {
        // Execution bodies are indexed by the shared M6502 assembly definitions.
        // No per-opcode switch, delegate allocations, or forwarding handlers.
        private static int _ASM_ADC(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int address = (int)instruction.Reg0;
            byte mode = cpu.currentMode;
            if (mode == 3 || mode == 4)
                address = (byte)(address + (mode == 3 ? cpu.X : cpu.Y));
            else if (mode == 6 || mode == 7)
            {
                int original = address;
                address = (address + (mode == 6 ? cpu.X : cpu.Y)) & 0xFFFF;
                cpu.pageCrossed = (original & 0xFF00) != (address & 0xFF00);
            }
            else if (mode == 8)
            {
                int pointer = (byte)(address + cpu.X);
                address = cpu.bus.Read_CPU(pointer);
                address |= cpu.bus.Read_CPU((byte)(pointer + 1)) << 8;
            }
            else if (mode == 9)
            {
                int pointer = address;
                int original = cpu.bus.Read_CPU(pointer);
                original |= cpu.bus.Read_CPU((byte)(pointer + 1)) << 8;
                address = (original + cpu.Y) & 0xFFFF;
                cpu.pageCrossed = (original & 0xFF00) != (address & 0xFF00);
            }
            int value = (cpu.immediateMode ? cpu.immediateValue : cpu.bus.Read_CPU(address));
            int sum = cpu.A + value + ((cpu.P & Carry) != 0 ? 1 : 0);
            if (((~(cpu.A ^ value) & (cpu.A ^ sum)) & 0x80) != 0)
                cpu.P |= Overflow;
            else
                cpu.P &= unchecked((byte)~Overflow);
            if (sum > 0xFF)
                cpu.P |= Carry;
            else
                cpu.P &= unchecked((byte)~Carry);
            cpu.A = (byte)sum;
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((cpu.A & 0xFF) == 0 ? Zero : 0) | (cpu.A & Negative));
            return 0;
        }

        private static int _ASM_AHX(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int address = (int)instruction.Reg0;
            byte mode = cpu.currentMode;
            if (mode == 6 || mode == 7)
            {
                address = (address + (mode == 6 ? cpu.X : cpu.Y)) & 0xFFFF;
            }
            else if (mode == 9)
            {
                int pointer = address;
                int original = cpu.bus.Read_CPU(pointer);
                original |= cpu.bus.Read_CPU((byte)(pointer + 1)) << 8;
                address = (original + cpu.Y) & 0xFFFF;
            }
            cpu.bus.Write_CPU(address, (byte)(cpu.A & cpu.X & ((address >> 8) + 1)));
            return 0;
        }

        private static int _ASM_ALR(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int address = (int)instruction.Reg0;
            cpu.A &= (cpu.immediateMode ? cpu.immediateValue : cpu.bus.Read_CPU(address));
            if ((cpu.A & 1) != 0)
                cpu.P |= Carry;
            else
                cpu.P &= unchecked((byte)~Carry);
            cpu.A >>= 1;
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((cpu.A & 0xFF) == 0 ? Zero : 0) | (cpu.A & Negative));
            return 0;
        }

        private static int _ASM_ANC(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int address = (int)instruction.Reg0;
            cpu.A &= (cpu.immediateMode ? cpu.immediateValue : cpu.bus.Read_CPU(address));
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((cpu.A & 0xFF) == 0 ? Zero : 0) | (cpu.A & Negative));
            if ((cpu.A & 0x80) != 0)
                cpu.P |= Carry;
            else
                cpu.P &= unchecked((byte)~Carry);
            return 0;
        }

        private static int _ASM_AND(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int address = (int)instruction.Reg0;
            byte mode = cpu.currentMode;
            if (mode == 3 || mode == 4)
                address = (byte)(address + (mode == 3 ? cpu.X : cpu.Y));
            else if (mode == 6 || mode == 7)
            {
                int original = address;
                address = (address + (mode == 6 ? cpu.X : cpu.Y)) & 0xFFFF;
                cpu.pageCrossed = (original & 0xFF00) != (address & 0xFF00);
            }
            else if (mode == 8)
            {
                int pointer = (byte)(address + cpu.X);
                address = cpu.bus.Read_CPU(pointer);
                address |= cpu.bus.Read_CPU((byte)(pointer + 1)) << 8;
            }
            else if (mode == 9)
            {
                int pointer = address;
                int original = cpu.bus.Read_CPU(pointer);
                original |= cpu.bus.Read_CPU((byte)(pointer + 1)) << 8;
                address = (original + cpu.Y) & 0xFFFF;
                cpu.pageCrossed = (original & 0xFF00) != (address & 0xFF00);
            }
            cpu.A &= (cpu.immediateMode ? cpu.immediateValue : cpu.bus.Read_CPU(address));
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((cpu.A & 0xFF) == 0 ? Zero : 0) | (cpu.A & Negative));
            return 0;
        }

        private static int _ASM_ARR(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int address = (int)instruction.Reg0;
            cpu.A &= (cpu.immediateMode ? cpu.immediateValue : cpu.bus.Read_CPU(address));
            cpu.A = (byte)((cpu.A >> 1) | ((cpu.P & Carry) != 0 ? 0x80 : 0));
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((cpu.A & 0xFF) == 0 ? Zero : 0) | (cpu.A & Negative));
            if ((cpu.A & 0x40) != 0)
                cpu.P |= Carry;
            else
                cpu.P &= unchecked((byte)~Carry);
            if (((cpu.A ^ (cpu.A << 1)) & 0x40) != 0)
                cpu.P |= Overflow;
            else
                cpu.P &= unchecked((byte)~Overflow);
            return 0;
        }

        private static int _ASM_ASL(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int value;
            int address = (int)instruction.Reg0;
            byte mode = cpu.currentMode;
            if (mode == 3 || mode == 4)
                address = (byte)(address + (mode == 3 ? cpu.X : cpu.Y));
            else if (mode == 6 || mode == 7)
            {
                address = (address + (mode == 6 ? cpu.X : cpu.Y)) & 0xFFFF;
            }
            bool accumulator = cpu.accumulatorMode;
            value = accumulator ? cpu.A : (cpu.immediateMode ? cpu.immediateValue : cpu.bus.Read_CPU(address));
            if (!accumulator) cpu.bus.Write_CPU(address, (byte)value);
            if ((value & 0x80) != 0)
                cpu.P |= Carry;
            else
                cpu.P &= unchecked((byte)~Carry);
            value = (value << 1) & 255;
            if (accumulator) cpu.A = (byte)value; else cpu.bus.Write_CPU(address, (byte)value);
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((value & 0xFF) == 0 ? Zero : 0) | (value & Negative));
            return 0;
        }

        private static int _ASM_AXS(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int value;
            int address = (int)instruction.Reg0;
            value = (cpu.A & cpu.X) - (cpu.immediateMode ? cpu.immediateValue : cpu.bus.Read_CPU(address));
            if (value >= 0)
                cpu.P |= Carry;
            else
                cpu.P &= unchecked((byte)~Carry);
            cpu.X = (byte)value;
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((cpu.X & 0xFF) == 0 ? Zero : 0) | (cpu.X & Negative));
            return 0;
        }

        private static int _ASM_BCC(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int offset = (sbyte)instruction.Reg0;
            if ((cpu.P & Carry) == 0)
            {
                ushort previous = cpu.runState->Address;
                cpu.runState->Address = (ushort)(cpu.runState->Address + offset);
                cpu.extraCycles++;
                if ((previous & 0xFF00) != (cpu.runState->Address & 0xFF00))
                    cpu.extraCycles++;
            }
            return 0;
        }

        private static int _ASM_BCS(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int offset = (sbyte)instruction.Reg0;
            if ((cpu.P & Carry) != 0)
            {
                ushort previous = cpu.runState->Address;
                cpu.runState->Address = (ushort)(cpu.runState->Address + offset);
                cpu.extraCycles++;
                if ((previous & 0xFF00) != (cpu.runState->Address & 0xFF00))
                    cpu.extraCycles++;
            }
            return 0;
        }

        private static int _ASM_BEQ(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int offset = (sbyte)instruction.Reg0;
            if ((cpu.P & Zero) != 0)
            {
                ushort previous = cpu.runState->Address;
                cpu.runState->Address = (ushort)(cpu.runState->Address + offset);
                cpu.extraCycles++;
                if ((previous & 0xFF00) != (cpu.runState->Address & 0xFF00))
                    cpu.extraCycles++;
            }
            return 0;
        }

        private static int _ASM_BIT(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int value;
            int address = (int)instruction.Reg0;
            value = (cpu.immediateMode ? cpu.immediateValue : cpu.bus.Read_CPU(address));
            if ((cpu.A & value) == 0)
                cpu.P |= Zero;
            else
                cpu.P &= unchecked((byte)~Zero);
            if ((value & 0x40) != 0)
                cpu.P |= Overflow;
            else
                cpu.P &= unchecked((byte)~Overflow);
            if ((value & 0x80) != 0)
                cpu.P |= Negative;
            else
                cpu.P &= unchecked((byte)~Negative);
            return 0;
        }

        private static int _ASM_BMI(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int offset = (sbyte)instruction.Reg0;
            if ((cpu.P & Negative) != 0)
            {
                ushort previous = cpu.runState->Address;
                cpu.runState->Address = (ushort)(cpu.runState->Address + offset);
                cpu.extraCycles++;
                if ((previous & 0xFF00) != (cpu.runState->Address & 0xFF00))
                    cpu.extraCycles++;
            }
            return 0;
        }

        private static int _ASM_BNE(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int offset = (sbyte)instruction.Reg0;
            if ((cpu.P & Zero) == 0)
            {
                ushort previous = cpu.runState->Address;
                cpu.runState->Address = (ushort)(cpu.runState->Address + offset);
                cpu.extraCycles++;
                if ((previous & 0xFF00) != (cpu.runState->Address & 0xFF00))
                    cpu.extraCycles++;
            }
            return 0;
        }

        private static int _ASM_BPL(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int offset = (sbyte)instruction.Reg0;
            if ((cpu.P & Negative) == 0)
            {
                ushort previous = cpu.runState->Address;
                cpu.runState->Address = (ushort)(cpu.runState->Address + offset);
                cpu.extraCycles++;
                if ((previous & 0xFF00) != (cpu.runState->Address & 0xFF00))
                    cpu.extraCycles++;
            }
            return 0;
        }

        private static int _ASM_BRK(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            cpu.runState->Address++;
            cpu.bus.Write_CPU(0x100 | cpu.SP, (byte)(cpu.runState->Address >> 8));
            cpu.SP--;
            cpu.bus.Write_CPU(0x100 | cpu.SP, (byte)cpu.runState->Address);
            cpu.SP--;
            cpu.bus.Write_CPU(0x100 | cpu.SP, (byte)(cpu.P | Break | Unused));
            cpu.SP--;
            cpu.P = (byte)((cpu.P | Interrupt | Unused) & ~Break);
            cpu.runState->Address = (ushort)(cpu.bus.Read(0xFFFE) | cpu.bus.Read(0xFFFF) << 8);
            return 0;
        }

        private static int _ASM_BVC(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int offset = (sbyte)instruction.Reg0;
            if ((cpu.P & Overflow) == 0)
            {
                ushort previous = cpu.runState->Address;
                cpu.runState->Address = (ushort)(cpu.runState->Address + offset);
                cpu.extraCycles++;
                if ((previous & 0xFF00) != (cpu.runState->Address & 0xFF00))
                    cpu.extraCycles++;
            }
            return 0;
        }

        private static int _ASM_BVS(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int offset = (sbyte)instruction.Reg0;
            if ((cpu.P & Overflow) != 0)
            {
                ushort previous = cpu.runState->Address;
                cpu.runState->Address = (ushort)(cpu.runState->Address + offset);
                cpu.extraCycles++;
                if ((previous & 0xFF00) != (cpu.runState->Address & 0xFF00))
                    cpu.extraCycles++;
            }
            return 0;
        }

        private static int _ASM_CLC(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            cpu.P &= unchecked((byte)~Carry);
            return 0;
        }

        private static int _ASM_CLD(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            cpu.P &= unchecked((byte)~Decimal);
            return 0;
        }

        private static int _ASM_CLI(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            cpu.irqMaskAtPoll = cpu.P & Interrupt;
            cpu.P &= unchecked((byte)~Interrupt);
            return 0;
        }

        private static int _ASM_CLV(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            cpu.P &= unchecked((byte)~Overflow);
            return 0;
        }

        private static int _ASM_CMP(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int address = (int)instruction.Reg0;
            byte mode = cpu.currentMode;
            if (mode == 3 || mode == 4)
                address = (byte)(address + (mode == 3 ? cpu.X : cpu.Y));
            else if (mode == 6 || mode == 7)
            {
                int original = address;
                address = (address + (mode == 6 ? cpu.X : cpu.Y)) & 0xFFFF;
                cpu.pageCrossed = (original & 0xFF00) != (address & 0xFF00);
            }
            else if (mode == 8)
            {
                int pointer = (byte)(address + cpu.X);
                address = cpu.bus.Read_CPU(pointer);
                address |= cpu.bus.Read_CPU((byte)(pointer + 1)) << 8;
            }
            else if (mode == 9)
            {
                int pointer = address;
                int original = cpu.bus.Read_CPU(pointer);
                original |= cpu.bus.Read_CPU((byte)(pointer + 1)) << 8;
                address = (original + cpu.Y) & 0xFFFF;
                cpu.pageCrossed = (original & 0xFF00) != (address & 0xFF00);
            }
            int difference = cpu.A - (cpu.immediateMode ? cpu.immediateValue : cpu.bus.Read_CPU(address));
            if (difference >= 0)
                cpu.P |= Carry;
            else
                cpu.P &= unchecked((byte)~Carry);
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((difference & 0xFF) == 0 ? Zero : 0) | (difference & Negative));
            return 0;
        }

        private static int _ASM_CPX(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int address = (int)instruction.Reg0;
            int difference = cpu.X - (cpu.immediateMode ? cpu.immediateValue : cpu.bus.Read_CPU(address));
            if (difference >= 0)
                cpu.P |= Carry;
            else
                cpu.P &= unchecked((byte)~Carry);
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((difference & 0xFF) == 0 ? Zero : 0) | (difference & Negative));
            return 0;
        }

        private static int _ASM_CPY(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int address = (int)instruction.Reg0;
            int difference = cpu.Y - (cpu.immediateMode ? cpu.immediateValue : cpu.bus.Read_CPU(address));
            if (difference >= 0)
                cpu.P |= Carry;
            else
                cpu.P &= unchecked((byte)~Carry);
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((difference & 0xFF) == 0 ? Zero : 0) | (difference & Negative));
            return 0;
        }

        private static int _ASM_DCP(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int value;
            int address = (int)instruction.Reg0;
            byte mode = cpu.currentMode;
            if (mode == 3 || mode == 4)
                address = (byte)(address + (mode == 3 ? cpu.X : cpu.Y));
            else if (mode == 6 || mode == 7)
            {
                address = (address + (mode == 6 ? cpu.X : cpu.Y)) & 0xFFFF;
            }
            else if (mode == 8)
            {
                int pointer = (byte)(address + cpu.X);
                address = cpu.bus.Read_CPU(pointer);
                address |= cpu.bus.Read_CPU((byte)(pointer + 1)) << 8;
            }
            else if (mode == 9)
            {
                int pointer = address;
                int original = cpu.bus.Read_CPU(pointer);
                original |= cpu.bus.Read_CPU((byte)(pointer + 1)) << 8;
                address = (original + cpu.Y) & 0xFFFF;
            }
            value = (cpu.immediateMode ? cpu.immediateValue : cpu.bus.Read_CPU(address));
            cpu.bus.Write_CPU(address, (byte)value);
            value = (value - 1) & 255;
            cpu.bus.Write_CPU(address, (byte)value);
            int difference = cpu.A - value;
            if (difference >= 0)
                cpu.P |= Carry;
            else
                cpu.P &= unchecked((byte)~Carry);
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((difference & 0xFF) == 0 ? Zero : 0) | (difference & Negative));
            return 0;
        }

        private static int _ASM_DEC(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int value;
            int address = (int)instruction.Reg0;
            byte mode = cpu.currentMode;
            if (mode == 3 || mode == 4)
                address = (byte)(address + (mode == 3 ? cpu.X : cpu.Y));
            else if (mode == 6 || mode == 7)
            {
                address = (address + (mode == 6 ? cpu.X : cpu.Y)) & 0xFFFF;
            }
            value = (cpu.immediateMode ? cpu.immediateValue : cpu.bus.Read_CPU(address));
            cpu.bus.Write_CPU(address, (byte)value);
            value = (value - 1) & 255;
            cpu.bus.Write_CPU(address, (byte)value);
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((value & 0xFF) == 0 ? Zero : 0) | (value & Negative));
            return 0;
        }

        private static int _ASM_DEX(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            cpu.X--;
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((cpu.X & 0xFF) == 0 ? Zero : 0) | (cpu.X & Negative));
            return 0;
        }

        private static int _ASM_DEY(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            cpu.Y--;
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((cpu.Y & 0xFF) == 0 ? Zero : 0) | (cpu.Y & Negative));
            return 0;
        }

        private static int _ASM_EOR(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int address = (int)instruction.Reg0;
            byte mode = cpu.currentMode;
            if (mode == 3 || mode == 4)
                address = (byte)(address + (mode == 3 ? cpu.X : cpu.Y));
            else if (mode == 6 || mode == 7)
            {
                int original = address;
                address = (address + (mode == 6 ? cpu.X : cpu.Y)) & 0xFFFF;
                cpu.pageCrossed = (original & 0xFF00) != (address & 0xFF00);
            }
            else if (mode == 8)
            {
                int pointer = (byte)(address + cpu.X);
                address = cpu.bus.Read_CPU(pointer);
                address |= cpu.bus.Read_CPU((byte)(pointer + 1)) << 8;
            }
            else if (mode == 9)
            {
                int pointer = address;
                int original = cpu.bus.Read_CPU(pointer);
                original |= cpu.bus.Read_CPU((byte)(pointer + 1)) << 8;
                address = (original + cpu.Y) & 0xFFFF;
                cpu.pageCrossed = (original & 0xFF00) != (address & 0xFF00);
            }
            cpu.A ^= (cpu.immediateMode ? cpu.immediateValue : cpu.bus.Read_CPU(address));
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((cpu.A & 0xFF) == 0 ? Zero : 0) | (cpu.A & Negative));
            return 0;
        }

        private static int _ASM_INC(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int value;
            int address = (int)instruction.Reg0;
            byte mode = cpu.currentMode;
            if (mode == 3 || mode == 4)
                address = (byte)(address + (mode == 3 ? cpu.X : cpu.Y));
            else if (mode == 6 || mode == 7)
            {
                address = (address + (mode == 6 ? cpu.X : cpu.Y)) & 0xFFFF;
            }
            value = (cpu.immediateMode ? cpu.immediateValue : cpu.bus.Read_CPU(address));
            cpu.bus.Write_CPU(address, (byte)value);
            value = (value + 1) & 255;
            cpu.bus.Write_CPU(address, (byte)value);
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((value & 0xFF) == 0 ? Zero : 0) | (value & Negative));
            return 0;
        }

        private static int _ASM_INX(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            cpu.X++;
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((cpu.X & 0xFF) == 0 ? Zero : 0) | (cpu.X & Negative));
            return 0;
        }

        private static int _ASM_INY(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            cpu.Y++;
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((cpu.Y & 0xFF) == 0 ? Zero : 0) | (cpu.Y & Negative));
            return 0;
        }

        private static int _ASM_ISC(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int value;
            int address = (int)instruction.Reg0;
            byte mode = cpu.currentMode;
            if (mode == 3 || mode == 4)
                address = (byte)(address + (mode == 3 ? cpu.X : cpu.Y));
            else if (mode == 6 || mode == 7)
            {
                address = (address + (mode == 6 ? cpu.X : cpu.Y)) & 0xFFFF;
            }
            else if (mode == 8)
            {
                int pointer = (byte)(address + cpu.X);
                address = cpu.bus.Read_CPU(pointer);
                address |= cpu.bus.Read_CPU((byte)(pointer + 1)) << 8;
            }
            else if (mode == 9)
            {
                int pointer = address;
                int original = cpu.bus.Read_CPU(pointer);
                original |= cpu.bus.Read_CPU((byte)(pointer + 1)) << 8;
                address = (original + cpu.Y) & 0xFFFF;
            }
            value = (cpu.immediateMode ? cpu.immediateValue : cpu.bus.Read_CPU(address));
            cpu.bus.Write_CPU(address, (byte)value);
            value = (value + 1) & 255;
            cpu.bus.Write_CPU(address, (byte)value);
            value ^= 0xFF;
            int sum = cpu.A + value + ((cpu.P & Carry) != 0 ? 1 : 0);
            if (((~(cpu.A ^ value) & (cpu.A ^ sum)) & 0x80) != 0)
                cpu.P |= Overflow;
            else
                cpu.P &= unchecked((byte)~Overflow);
            if (sum > 0xFF)
                cpu.P |= Carry;
            else
                cpu.P &= unchecked((byte)~Carry);
            cpu.A = (byte)sum;
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((cpu.A & 0xFF) == 0 ? Zero : 0) | (cpu.A & Negative));
            return 0;
        }

        private static int _ASM_JMP(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int address = (int)instruction.Reg0;
            byte mode = cpu.currentMode;
            if (mode == 10)
            {
                int pointer = address;
                address = cpu.bus.Read_CPU(pointer);
                address |= cpu.bus.Read_CPU((pointer & 0xFF00) | ((pointer + 1) & 0xFF)) << 8;
            }
            cpu.runState->Address = (ushort)address;
            return 0;
        }

        private static int _ASM_JSR(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int value;
            int address = (int)instruction.Reg0;
            value = cpu.runState->Address - 1;
            cpu.bus.Write_CPU(0x100 | cpu.SP, (byte)(value >> 8));
            cpu.SP--;
            cpu.bus.Write_CPU(0x100 | cpu.SP, (byte)value);
            cpu.SP--;
            cpu.runState->Address = (ushort)address;
            return 0;
        }

        private static int _ASM_KIL(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            cpu.Jammed = true;
            return 0;
        }

        private static int _ASM_LAS(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int value;
            int address = (int)instruction.Reg0;
            address = (address + cpu.Y) & 0xFFFF;
            value = (cpu.immediateMode ? cpu.immediateValue : cpu.bus.Read_CPU(address)) & cpu.SP;
            cpu.A = cpu.X = cpu.SP = (byte)value;
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((value & 0xFF) == 0 ? Zero : 0) | (value & Negative));
            return 0;
        }

        private static int _ASM_LAX(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int address = (int)instruction.Reg0;
            byte mode = cpu.currentMode;
            if (mode == 3 || mode == 4)
                address = (byte)(address + (mode == 3 ? cpu.X : cpu.Y));
            else if (mode == 6 || mode == 7)
            {
                int original = address;
                address = (address + (mode == 6 ? cpu.X : cpu.Y)) & 0xFFFF;
                cpu.pageCrossed = (original & 0xFF00) != (address & 0xFF00);
            }
            else if (mode == 8)
            {
                int pointer = (byte)(address + cpu.X);
                address = cpu.bus.Read_CPU(pointer);
                address |= cpu.bus.Read_CPU((byte)(pointer + 1)) << 8;
            }
            else if (mode == 9)
            {
                int pointer = address;
                int original = cpu.bus.Read_CPU(pointer);
                original |= cpu.bus.Read_CPU((byte)(pointer + 1)) << 8;
                address = (original + cpu.Y) & 0xFFFF;
                cpu.pageCrossed = (original & 0xFF00) != (address & 0xFF00);
            }
            cpu.A = cpu.X = (cpu.immediateMode ? cpu.immediateValue : cpu.bus.Read_CPU(address));
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((cpu.A & 0xFF) == 0 ? Zero : 0) | (cpu.A & Negative));
            return 0;
        }

        private static int _ASM_LDA(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int address = (int)instruction.Reg0;
            byte mode = cpu.currentMode;
            if (mode == 3 || mode == 4)
                address = (byte)(address + (mode == 3 ? cpu.X : cpu.Y));
            else if (mode == 6 || mode == 7)
            {
                int original = address;
                address = (address + (mode == 6 ? cpu.X : cpu.Y)) & 0xFFFF;
                cpu.pageCrossed = (original & 0xFF00) != (address & 0xFF00);
            }
            else if (mode == 8)
            {
                int pointer = (byte)(address + cpu.X);
                address = cpu.bus.Read_CPU(pointer);
                address |= cpu.bus.Read_CPU((byte)(pointer + 1)) << 8;
            }
            else if (mode == 9)
            {
                int pointer = address;
                int original = cpu.bus.Read_CPU(pointer);
                original |= cpu.bus.Read_CPU((byte)(pointer + 1)) << 8;
                address = (original + cpu.Y) & 0xFFFF;
                cpu.pageCrossed = (original & 0xFF00) != (address & 0xFF00);
            }
            cpu.A = (cpu.immediateMode ? cpu.immediateValue : cpu.bus.Read_CPU(address));
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((cpu.A & 0xFF) == 0 ? Zero : 0) | (cpu.A & Negative));
            return 0;
        }

        private static int _ASM_LDX(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int address = (int)instruction.Reg0;
            byte mode = cpu.currentMode;
            if (mode == 3 || mode == 4)
                address = (byte)(address + (mode == 3 ? cpu.X : cpu.Y));
            else if (mode == 6 || mode == 7)
            {
                int original = address;
                address = (address + (mode == 6 ? cpu.X : cpu.Y)) & 0xFFFF;
                cpu.pageCrossed = (original & 0xFF00) != (address & 0xFF00);
            }
            cpu.X = (cpu.immediateMode ? cpu.immediateValue : cpu.bus.Read_CPU(address));
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((cpu.X & 0xFF) == 0 ? Zero : 0) | (cpu.X & Negative));
            return 0;
        }

        private static int _ASM_LDY(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int address = (int)instruction.Reg0;
            byte mode = cpu.currentMode;
            if (mode == 3 || mode == 4)
                address = (byte)(address + (mode == 3 ? cpu.X : cpu.Y));
            else if (mode == 6 || mode == 7)
            {
                int original = address;
                address = (address + (mode == 6 ? cpu.X : cpu.Y)) & 0xFFFF;
                cpu.pageCrossed = (original & 0xFF00) != (address & 0xFF00);
            }
            cpu.Y = (cpu.immediateMode ? cpu.immediateValue : cpu.bus.Read_CPU(address));
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((cpu.Y & 0xFF) == 0 ? Zero : 0) | (cpu.Y & Negative));
            return 0;
        }

        private static int _ASM_LSR(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int value;
            int address = (int)instruction.Reg0;
            byte mode = cpu.currentMode;
            if (mode == 3 || mode == 4)
                address = (byte)(address + (mode == 3 ? cpu.X : cpu.Y));
            else if (mode == 6 || mode == 7)
            {
                address = (address + (mode == 6 ? cpu.X : cpu.Y)) & 0xFFFF;
            }
            bool accumulator = cpu.accumulatorMode;
            value = accumulator ? cpu.A : (cpu.immediateMode ? cpu.immediateValue : cpu.bus.Read_CPU(address));
            if (!accumulator) cpu.bus.Write_CPU(address, (byte)value);
            if ((value & 1) != 0)
                cpu.P |= Carry;
            else
                cpu.P &= unchecked((byte)~Carry);
            value >>= 1;
            if (accumulator) cpu.A = (byte)value; else cpu.bus.Write_CPU(address, (byte)value);
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((value & 0xFF) == 0 ? Zero : 0) | (value & Negative));
            return 0;
        }

        private static int _ASM_NOP(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int address = (int)instruction.Reg0;
            byte mode = cpu.currentMode;
            if (mode == 3 || mode == 4)
                address = (byte)(address + (mode == 3 ? cpu.X : cpu.Y));
            else if (mode == 6 || mode == 7)
            {
                int original = address;
                address = (address + (mode == 6 ? cpu.X : cpu.Y)) & 0xFFFF;
                cpu.pageCrossed = (original & 0xFF00) != (address & 0xFF00);
            }
            if (instruction.Width > 1 && !cpu.immediateMode) cpu.bus.Read_CPU(address);
            return 0;
        }

        private static int _ASM_ORA(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int address = (int)instruction.Reg0;
            byte mode = cpu.currentMode;
            if (mode == 3 || mode == 4)
                address = (byte)(address + (mode == 3 ? cpu.X : cpu.Y));
            else if (mode == 6 || mode == 7)
            {
                int original = address;
                address = (address + (mode == 6 ? cpu.X : cpu.Y)) & 0xFFFF;
                cpu.pageCrossed = (original & 0xFF00) != (address & 0xFF00);
            }
            else if (mode == 8)
            {
                int pointer = (byte)(address + cpu.X);
                address = cpu.bus.Read_CPU(pointer);
                address |= cpu.bus.Read_CPU((byte)(pointer + 1)) << 8;
            }
            else if (mode == 9)
            {
                int pointer = address;
                int original = cpu.bus.Read_CPU(pointer);
                original |= cpu.bus.Read_CPU((byte)(pointer + 1)) << 8;
                address = (original + cpu.Y) & 0xFFFF;
                cpu.pageCrossed = (original & 0xFF00) != (address & 0xFF00);
            }
            cpu.A |= (cpu.immediateMode ? cpu.immediateValue : cpu.bus.Read_CPU(address));
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((cpu.A & 0xFF) == 0 ? Zero : 0) | (cpu.A & Negative));
            return 0;
        }

        private static int _ASM_PHA(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            cpu.bus.Write_CPU(0x100 | cpu.SP, cpu.A);
            cpu.SP--;
            return 0;
        }

        private static int _ASM_PHP(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            cpu.bus.Write_CPU(0x100 | cpu.SP, (byte)(cpu.P | Break | Unused));
            cpu.SP--;
            return 0;
        }

        private static int _ASM_PLA(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            cpu.SP++;
            cpu.A = cpu.bus.Read_CPU(0x100 | cpu.SP);
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((cpu.A & 0xFF) == 0 ? Zero : 0) | (cpu.A & Negative));
            return 0;
        }

        private static int _ASM_PLP(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            cpu.irqMaskAtPoll = cpu.P & Interrupt;
            cpu.SP++;
            cpu.P = (byte)((cpu.bus.Read_CPU(0x100 | cpu.SP) & ~Break) | Unused);
            return 0;
        }

        private static int _ASM_RLA(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int value;
            int address = (int)instruction.Reg0;
            byte mode = cpu.currentMode;
            if (mode == 3 || mode == 4)
                address = (byte)(address + (mode == 3 ? cpu.X : cpu.Y));
            else if (mode == 6 || mode == 7)
            {
                address = (address + (mode == 6 ? cpu.X : cpu.Y)) & 0xFFFF;
            }
            else if (mode == 8)
            {
                int pointer = (byte)(address + cpu.X);
                address = cpu.bus.Read_CPU(pointer);
                address |= cpu.bus.Read_CPU((byte)(pointer + 1)) << 8;
            }
            else if (mode == 9)
            {
                int pointer = address;
                int original = cpu.bus.Read_CPU(pointer);
                original |= cpu.bus.Read_CPU((byte)(pointer + 1)) << 8;
                address = (original + cpu.Y) & 0xFFFF;
            }
            value = (cpu.immediateMode ? cpu.immediateValue : cpu.bus.Read_CPU(address));
            cpu.bus.Write_CPU(address, (byte)value);
            int carry = (cpu.P & Carry) != 0 ? 1 : 0;
            if ((value & 128) != 0)
                cpu.P |= Carry;
            else
                cpu.P &= unchecked((byte)~Carry);
            value = ((value << 1) | carry) & 255;
            cpu.bus.Write_CPU(address, (byte)value);
            cpu.A &= (byte)value;
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((cpu.A & 0xFF) == 0 ? Zero : 0) | (cpu.A & Negative));
            return 0;
        }

        private static int _ASM_ROL(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int value;
            int carry;
            int address = (int)instruction.Reg0;
            byte mode = cpu.currentMode;
            if (mode == 3 || mode == 4)
                address = (byte)(address + (mode == 3 ? cpu.X : cpu.Y));
            else if (mode == 6 || mode == 7)
            {
                address = (address + (mode == 6 ? cpu.X : cpu.Y)) & 0xFFFF;
            }
            bool accumulator = cpu.accumulatorMode;
            value = accumulator ? cpu.A : (cpu.immediateMode ? cpu.immediateValue : cpu.bus.Read_CPU(address));
            if (!accumulator) cpu.bus.Write_CPU(address, (byte)value);
            carry = (cpu.P & Carry) != 0 ? 1 : 0;
            if ((value & 128) != 0)
                cpu.P |= Carry;
            else
                cpu.P &= unchecked((byte)~Carry);
            value = ((value << 1) | carry) & 255;
            if (accumulator) cpu.A = (byte)value; else cpu.bus.Write_CPU(address, (byte)value);
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((value & 0xFF) == 0 ? Zero : 0) | (value & Negative));
            return 0;
        }

        private static int _ASM_ROR(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int value;
            int carry;
            int address = (int)instruction.Reg0;
            byte mode = cpu.currentMode;
            if (mode == 3 || mode == 4)
                address = (byte)(address + (mode == 3 ? cpu.X : cpu.Y));
            else if (mode == 6 || mode == 7)
            {
                address = (address + (mode == 6 ? cpu.X : cpu.Y)) & 0xFFFF;
            }
            bool accumulator = cpu.accumulatorMode;
            value = accumulator ? cpu.A : (cpu.immediateMode ? cpu.immediateValue : cpu.bus.Read_CPU(address));
            if (!accumulator) cpu.bus.Write_CPU(address, (byte)value);
            carry = (cpu.P & Carry) != 0 ? 128 : 0;
            if ((value & 1) != 0)
                cpu.P |= Carry;
            else
                cpu.P &= unchecked((byte)~Carry);
            value = (value >> 1) | carry;
            if (accumulator) cpu.A = (byte)value; else cpu.bus.Write_CPU(address, (byte)value);
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((value & 0xFF) == 0 ? Zero : 0) | (value & Negative));
            return 0;
        }

        private static int _ASM_RRA(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int value;
            int carry;
            int address = (int)instruction.Reg0;
            byte mode = cpu.currentMode;
            if (mode == 3 || mode == 4)
                address = (byte)(address + (mode == 3 ? cpu.X : cpu.Y));
            else if (mode == 6 || mode == 7)
            {
                address = (address + (mode == 6 ? cpu.X : cpu.Y)) & 0xFFFF;
            }
            else if (mode == 8)
            {
                int pointer = (byte)(address + cpu.X);
                address = cpu.bus.Read_CPU(pointer);
                address |= cpu.bus.Read_CPU((byte)(pointer + 1)) << 8;
            }
            else if (mode == 9)
            {
                int pointer = address;
                int original = cpu.bus.Read_CPU(pointer);
                original |= cpu.bus.Read_CPU((byte)(pointer + 1)) << 8;
                address = (original + cpu.Y) & 0xFFFF;
            }
            value = (cpu.immediateMode ? cpu.immediateValue : cpu.bus.Read_CPU(address));
            cpu.bus.Write_CPU(address, (byte)value);
            carry = (cpu.P & Carry) != 0 ? 128 : 0;
            if ((value & 1) != 0)
                cpu.P |= Carry;
            else
                cpu.P &= unchecked((byte)~Carry);
            value = (value >> 1) | carry;
            cpu.bus.Write_CPU(address, (byte)value);
            int sum = cpu.A + value + ((cpu.P & Carry) != 0 ? 1 : 0);
            if (((~(cpu.A ^ value) & (cpu.A ^ sum)) & 0x80) != 0)
                cpu.P |= Overflow;
            else
                cpu.P &= unchecked((byte)~Overflow);
            if (sum > 0xFF)
                cpu.P |= Carry;
            else
                cpu.P &= unchecked((byte)~Carry);
            cpu.A = (byte)sum;
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((cpu.A & 0xFF) == 0 ? Zero : 0) | (cpu.A & Negative));
            return 0;
        }

        private static int _ASM_RTI(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            cpu.SP++;
            cpu.P = (byte)((cpu.bus.Read_CPU(0x100 | cpu.SP) & ~Break) | Unused);
            cpu.SP++;
            int low = cpu.bus.Read_CPU(0x100 | cpu.SP);
            cpu.SP++;
            int high = cpu.bus.Read_CPU(0x100 | cpu.SP);
            cpu.runState->Address = (ushort)(low | high << 8);
            return 0;
        }

        private static int _ASM_RTS(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            cpu.SP++;
            int low = cpu.bus.Read_CPU(0x100 | cpu.SP);
            cpu.SP++;
            int high = cpu.bus.Read_CPU(0x100 | cpu.SP);
            cpu.runState->Address = (ushort)((low | high << 8) + 1);
            return 0;
        }

        private static int _ASM_SAX(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int address = (int)instruction.Reg0;
            byte mode = cpu.currentMode;
            if (mode == 3 || mode == 4)
                address = (byte)(address + (mode == 3 ? cpu.X : cpu.Y));
            else if (mode == 8)
            {
                int pointer = (byte)(address + cpu.X);
                address = cpu.bus.Read_CPU(pointer);
                address |= cpu.bus.Read_CPU((byte)(pointer + 1)) << 8;
            }
            cpu.bus.Write_CPU(address, (byte)(cpu.A & cpu.X));
            return 0;
        }

        private static int _ASM_SBC(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int address = (int)instruction.Reg0;
            byte mode = cpu.currentMode;
            if (mode == 3 || mode == 4)
                address = (byte)(address + (mode == 3 ? cpu.X : cpu.Y));
            else if (mode == 6 || mode == 7)
            {
                int original = address;
                address = (address + (mode == 6 ? cpu.X : cpu.Y)) & 0xFFFF;
                cpu.pageCrossed = (original & 0xFF00) != (address & 0xFF00);
            }
            else if (mode == 8)
            {
                int pointer = (byte)(address + cpu.X);
                address = cpu.bus.Read_CPU(pointer);
                address |= cpu.bus.Read_CPU((byte)(pointer + 1)) << 8;
            }
            else if (mode == 9)
            {
                int pointer = address;
                int original = cpu.bus.Read_CPU(pointer);
                original |= cpu.bus.Read_CPU((byte)(pointer + 1)) << 8;
                address = (original + cpu.Y) & 0xFFFF;
                cpu.pageCrossed = (original & 0xFF00) != (address & 0xFF00);
            }
            int value = (cpu.immediateMode ? cpu.immediateValue : cpu.bus.Read_CPU(address));
            int sum = cpu.A + (value ^ 0xFF) + ((cpu.P & Carry) != 0 ? 1 : 0);
            if ((((cpu.A ^ value) & (cpu.A ^ sum)) & 0x80) != 0)
                cpu.P |= Overflow;
            else
                cpu.P &= unchecked((byte)~Overflow);
            if (sum > 0xFF)
                cpu.P |= Carry;
            else
                cpu.P &= unchecked((byte)~Carry);
            cpu.A = (byte)sum;
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((cpu.A & 0xFF) == 0 ? Zero : 0) | (cpu.A & Negative));
            return 0;
        }

        private static int _ASM_SEC(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            cpu.P |= Carry;
            return 0;
        }

        private static int _ASM_SED(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            cpu.P |= Decimal;
            return 0;
        }

        private static int _ASM_SEI(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            cpu.irqMaskAtPoll = cpu.P & Interrupt;
            cpu.P |= Interrupt;
            return 0;
        }

        private static int _ASM_SHX(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int address = (int)instruction.Reg0;
            address = (address + cpu.Y) & 0xFFFF;
            cpu.bus.Write_CPU(address, (byte)(cpu.X & ((address >> 8) + 1)));
            return 0;
        }

        private static int _ASM_SHY(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int address = (int)instruction.Reg0;
            address = (address + cpu.X) & 0xFFFF;
            cpu.bus.Write_CPU(address, (byte)(cpu.Y & ((address >> 8) + 1)));
            return 0;
        }

        private static int _ASM_SLO(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int value;
            int address = (int)instruction.Reg0;
            byte mode = cpu.currentMode;
            if (mode == 3 || mode == 4)
                address = (byte)(address + (mode == 3 ? cpu.X : cpu.Y));
            else if (mode == 6 || mode == 7)
            {
                address = (address + (mode == 6 ? cpu.X : cpu.Y)) & 0xFFFF;
            }
            else if (mode == 8)
            {
                int pointer = (byte)(address + cpu.X);
                address = cpu.bus.Read_CPU(pointer);
                address |= cpu.bus.Read_CPU((byte)(pointer + 1)) << 8;
            }
            else if (mode == 9)
            {
                int pointer = address;
                int original = cpu.bus.Read_CPU(pointer);
                original |= cpu.bus.Read_CPU((byte)(pointer + 1)) << 8;
                address = (original + cpu.Y) & 0xFFFF;
            }
            value = (cpu.immediateMode ? cpu.immediateValue : cpu.bus.Read_CPU(address));
            cpu.bus.Write_CPU(address, (byte)value);
            if ((value & 128) != 0)
                cpu.P |= Carry;
            else
                cpu.P &= unchecked((byte)~Carry);
            value = (value << 1) & 255;
            cpu.bus.Write_CPU(address, (byte)value);
            cpu.A |= (byte)value;
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((cpu.A & 0xFF) == 0 ? Zero : 0) | (cpu.A & Negative));
            return 0;
        }

        private static int _ASM_SRE(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int value;
            int address = (int)instruction.Reg0;
            byte mode = cpu.currentMode;
            if (mode == 3 || mode == 4)
                address = (byte)(address + (mode == 3 ? cpu.X : cpu.Y));
            else if (mode == 6 || mode == 7)
            {
                address = (address + (mode == 6 ? cpu.X : cpu.Y)) & 0xFFFF;
            }
            else if (mode == 8)
            {
                int pointer = (byte)(address + cpu.X);
                address = cpu.bus.Read_CPU(pointer);
                address |= cpu.bus.Read_CPU((byte)(pointer + 1)) << 8;
            }
            else if (mode == 9)
            {
                int pointer = address;
                int original = cpu.bus.Read_CPU(pointer);
                original |= cpu.bus.Read_CPU((byte)(pointer + 1)) << 8;
                address = (original + cpu.Y) & 0xFFFF;
            }
            value = (cpu.immediateMode ? cpu.immediateValue : cpu.bus.Read_CPU(address));
            cpu.bus.Write_CPU(address, (byte)value);
            if ((value & 1) != 0)
                cpu.P |= Carry;
            else
                cpu.P &= unchecked((byte)~Carry);
            value >>= 1;
            cpu.bus.Write_CPU(address, (byte)value);
            cpu.A ^= (byte)value;
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((cpu.A & 0xFF) == 0 ? Zero : 0) | (cpu.A & Negative));
            return 0;
        }

        private static int _ASM_STA(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int address = (int)instruction.Reg0;
            byte mode = cpu.currentMode;
            if (mode == 3 || mode == 4)
                address = (byte)(address + (mode == 3 ? cpu.X : cpu.Y));
            else if (mode == 6 || mode == 7)
            {
                address = (address + (mode == 6 ? cpu.X : cpu.Y)) & 0xFFFF;
            }
            else if (mode == 8)
            {
                int pointer = (byte)(address + cpu.X);
                address = cpu.bus.Read_CPU(pointer);
                address |= cpu.bus.Read_CPU((byte)(pointer + 1)) << 8;
            }
            else if (mode == 9)
            {
                int pointer = address;
                int original = cpu.bus.Read_CPU(pointer);
                original |= cpu.bus.Read_CPU((byte)(pointer + 1)) << 8;
                address = (original + cpu.Y) & 0xFFFF;
            }
            cpu.bus.Write_CPU(address, cpu.A);
            return 0;
        }

        private static int _ASM_STX(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int address = (int)instruction.Reg0;
            byte mode = cpu.currentMode;
            if (mode == 3 || mode == 4)
                address = (byte)(address + (mode == 3 ? cpu.X : cpu.Y));
            cpu.bus.Write_CPU(address, cpu.X);
            return 0;
        }

        private static int _ASM_STY(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int address = (int)instruction.Reg0;
            byte mode = cpu.currentMode;
            if (mode == 3 || mode == 4)
                address = (byte)(address + (mode == 3 ? cpu.X : cpu.Y));
            cpu.bus.Write_CPU(address, cpu.Y);
            return 0;
        }

        private static int _ASM_TAS(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int address = (int)instruction.Reg0;
            address = (address + cpu.Y) & 0xFFFF;
            cpu.SP = (byte)(cpu.A & cpu.X);
            cpu.bus.Write_CPU(address, (byte)(cpu.SP & ((address >> 8) + 1)));
            return 0;
        }

        private static int _ASM_TAX(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            cpu.X = cpu.A;
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((cpu.X & 0xFF) == 0 ? Zero : 0) | (cpu.X & Negative));
            return 0;
        }

        private static int _ASM_TAY(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            cpu.Y = cpu.A;
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((cpu.Y & 0xFF) == 0 ? Zero : 0) | (cpu.Y & Negative));
            return 0;
        }

        private static int _ASM_TSX(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            cpu.X = cpu.SP;
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((cpu.X & 0xFF) == 0 ? Zero : 0) | (cpu.X & Negative));
            return 0;
        }

        private static int _ASM_TXA(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            cpu.A = cpu.X;
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((cpu.A & 0xFF) == 0 ? Zero : 0) | (cpu.A & Negative));
            return 0;
        }

        private static int _ASM_TXS(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            cpu.SP = cpu.X;
            return 0;
        }

        private static int _ASM_TYA(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            cpu.A = cpu.Y;
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((cpu.A & 0xFF) == 0 ? Zero : 0) | (cpu.A & Negative));
            return 0;
        }

        private static int _ASM_XAA(CPU cpu, ref M6502.ICacheEntry instruction)
        {
            int address = (int)instruction.Reg0;
            cpu.A = (byte)(cpu.X & (cpu.immediateMode ? cpu.immediateValue : cpu.bus.Read_CPU(address)));
            cpu.P = (byte)((cpu.P & ~(Zero | Negative)) | ((cpu.A & 0xFF) == 0 ? Zero : 0) | (cpu.A & Negative));
            return 0;
        }

    }
}
