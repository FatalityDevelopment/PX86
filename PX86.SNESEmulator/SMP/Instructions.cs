using PX86;

namespace PX86.SNESEmulator.SMP
{
    public unsafe partial class SMP
    {
        public static int _ASM_UNIMPLEMENTED(SMP cpu, ref SPC700.ICacheEntry op)
        {
            return UnknownInstruction;
        }

        //========================================================================================================== Transfers
        public static int _ASM_MOV(SMP cpu, ref SPC700.ICacheEntry op)
        {
            byte opcode = cpu.runState->Opcode;
            byte first = cpu.instructionBytes[1];
            ushort absolute = (ushort)(first | (cpu.instructionBytes[2] << 8));
            ushort page = (ushort)(((*cpu.P & FLAG_P) != 0 ? 0x100 : 0) | first);
            ushort address = 0;
            int readRegister = -1;
            int writeRegister = -1;
            int flagRegister = A;
            bool updateFlags = true;
            bool incrementX = false;

            switch (opcode)
            {
                case 0xE8:
                    cpu.GPr[A].u8 = first;
                    break;

                case 0xCD:
                    cpu.GPr[X].u8 = first;
                    flagRegister = X;
                    break;

                case 0x8D:
                    cpu.GPr[Y].u8 = first;
                    flagRegister = Y;
                    break;

                case 0xE4:
                    address = page;
                    readRegister = A;
                    break;

                case 0xF4:
                    address = (ushort)((page & 0xFF00) | (byte)(first + cpu.GPr[X].u8));
                    readRegister = A;
                    break;

                case 0xE5:
                    address = absolute;
                    readRegister = A;
                    break;

                case 0xF5:
                    address = (ushort)(absolute + cpu.GPr[X].u8);
                    readRegister = A;
                    break;

                case 0xF6:
                    address = (ushort)(absolute + cpu.GPr[Y].u8);
                    readRegister = A;
                    break;

                case 0xE6:
                    address = (ushort)((page & 0xFF00) | cpu.GPr[X].u8);
                    readRegister = A;
                    break;

                case 0xBF:
                    address = (ushort)((page & 0xFF00) | cpu.GPr[X].u8);
                    readRegister = A;
                    incrementX = true;
                    break;

                case 0xE7:
                case 0xF7:
                case 0xC7:
                case 0xD7:
                {
                    ushort basePage = (ushort)(page & 0xFF00);
                    byte pointer = first;
                    if (opcode == 0xE7 || opcode == 0xC7)
                        pointer += cpu.GPr[X].u8;

                    int result = cpu.bus.Read_SMP(cpu, (ushort)(basePage | pointer), TMP, 8);
                    if (result < 0)
                        return result;
                    byte low = cpu.GPr[TMP].u8;
                    result = cpu.bus.Read_SMP(cpu, (ushort)(basePage | (byte)(pointer + 1)), TMP, 8);
                    if (result < 0)
                        return result;

                    address = (ushort)(low | (cpu.GPr[TMP].u8 << 8));
                    if (opcode == 0xF7 || opcode == 0xD7)
                        address += cpu.GPr[Y].u8;

                    if (opcode == 0xE7 || opcode == 0xF7)
                        readRegister = A;
                    else
                        writeRegister = A;
                    break;
                }

                case 0xF8:
                    address = page;
                    readRegister = X;
                    break;

                case 0xF9:
                    address = (ushort)((page & 0xFF00) | (byte)(first + cpu.GPr[Y].u8));
                    readRegister = X;
                    break;

                case 0xE9:
                    address = absolute;
                    readRegister = X;
                    break;

                case 0xEB:
                    address = page;
                    readRegister = Y;
                    break;

                case 0xFB:
                    address = (ushort)((page & 0xFF00) | (byte)(first + cpu.GPr[X].u8));
                    readRegister = Y;
                    break;

                case 0xEC:
                    address = absolute;
                    readRegister = Y;
                    break;

                case 0xC4:
                    address = page;
                    writeRegister = A;
                    break;

                case 0xD4:
                    address = (ushort)((page & 0xFF00) | (byte)(first + cpu.GPr[X].u8));
                    writeRegister = A;
                    break;

                case 0xC5:
                    address = absolute;
                    writeRegister = A;
                    break;

                case 0xD5:
                    address = (ushort)(absolute + cpu.GPr[X].u8);
                    writeRegister = A;
                    break;

                case 0xD6:
                    address = (ushort)(absolute + cpu.GPr[Y].u8);
                    writeRegister = A;
                    break;

                case 0xC6:
                    address = (ushort)((page & 0xFF00) | cpu.GPr[X].u8);
                    writeRegister = A;
                    break;

                case 0xAF:
                    address = (ushort)((page & 0xFF00) | cpu.GPr[X].u8);
                    writeRegister = A;
                    incrementX = true;
                    break;

                case 0xD8:
                    address = page;
                    writeRegister = X;
                    break;

                case 0xD9:
                    address = (ushort)((page & 0xFF00) | (byte)(first + cpu.GPr[Y].u8));
                    writeRegister = X;
                    break;

                case 0xC9:
                    address = absolute;
                    writeRegister = X;
                    break;

                case 0xCB:
                    address = page;
                    writeRegister = Y;
                    break;

                case 0xDB:
                    address = (ushort)((page & 0xFF00) | (byte)(first + cpu.GPr[X].u8));
                    writeRegister = Y;
                    break;

                case 0xCC:
                    address = absolute;
                    writeRegister = Y;
                    break;

                case 0x8F:
                    cpu.GPr[DATA].u8 = first;
                    address = (ushort)((page & 0xFF00) | cpu.instructionBytes[2]);
                    writeRegister = DATA;
                    break;

                case 0xFA:
                {
                    int result = cpu.bus.Read_SMP(cpu, page, TMP, 8);
                    if (result != 0)
                        return result;

                    address = (ushort)((page & 0xFF00) | cpu.instructionBytes[2]);
                    return cpu.bus.Write_SMP(cpu, address, TMP, 8);
                }

                case 0x7D:
                    cpu.GPr[A].u8 = cpu.GPr[X].u8;
                    break;

                case 0xDD:
                    cpu.GPr[A].u8 = cpu.GPr[Y].u8;
                    break;

                case 0x5D:
                    cpu.GPr[X].u8 = cpu.GPr[A].u8;
                    flagRegister = X;
                    break;

                case 0xFD:
                    cpu.GPr[Y].u8 = cpu.GPr[A].u8;
                    flagRegister = Y;
                    break;

                case 0x9D:
                    cpu.GPr[X].u8 = cpu.GPr[SP].u8;
                    flagRegister = X;
                    break;

                case 0xBD:
                    cpu.GPr[SP].u8 = cpu.GPr[X].u8;
                    updateFlags = false;
                    break;

                default:
                    return UnknownInstruction;
            }

            if (readRegister >= 0)
            {
                int result = cpu.bus.Read_SMP(cpu, address, readRegister, 8);
                if (result != 0)
                    return result;

                flagRegister = readRegister;
            }

            if (writeRegister >= 0)
            {
                int result = cpu.bus.Write_SMP(cpu, address, writeRegister, 8);
                if (result != 0)
                    return result;

                updateFlags = false;
            }

            if (incrementX)
                cpu.GPr[X].u8++;

            if (updateFlags)
            {
                byte value = cpu.GPr[flagRegister].u8;
                *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z));

                if (value == 0)
                    *cpu.P |= FLAG_Z;

                if ((value & 0x80) != 0)
                    *cpu.P |= FLAG_N;
            }

            return 0;
        }

        public static int _ASM_MOVW(SMP cpu, ref SPC700.ICacheEntry op)
        {
            ushort page = (ushort)(((*cpu.P & FLAG_P) != 0 ? 0x100 : 0) | cpu.instructionBytes[1]);
            ushort next = (ushort)((page & 0xFF00) | (byte)(page + 1));

            if (cpu.runState->Opcode == 0xBA)
            {
                int result = cpu.bus.Read_SMP(cpu, page, A, 8);
                if (result != 0)
                    return result;

                result = cpu.bus.Read_SMP(cpu, next, Y, 8);
                if (result != 0)
                    return result;

                ushort value = (ushort)(cpu.GPr[A].u8 | (cpu.GPr[Y].u8 << 8));
                *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z));
                if (value == 0)
                    *cpu.P |= FLAG_Z;
                if ((value & 0x8000) != 0)
                    *cpu.P |= FLAG_N;
                return 0;
            }

            if (cpu.runState->Opcode == 0xDA)
            {
                int result = cpu.bus.Write_SMP(cpu, page, A, 8);
                if (result != 0)
                    return result;

                return cpu.bus.Write_SMP(cpu, next, Y, 8);
            }

            return UnknownInstruction;
        }

        //========================================================================================================== Condition Codes
        public static int _ASM_NOP(SMP cpu, ref SPC700.ICacheEntry op)
        {
            return 0;
        }

        public static int _ASM_CLRC(SMP cpu, ref SPC700.ICacheEntry op)
        {
            *cpu.P &= 0xFE;
            return 0;
        }

        public static int _ASM_SETC(SMP cpu, ref SPC700.ICacheEntry op)
        {
            *cpu.P |= FLAG_C;
            return 0;
        }

        public static int _ASM_NOTC(SMP cpu, ref SPC700.ICacheEntry op)
        {
            *cpu.P ^= FLAG_C;
            return 0;
        }

        public static int _ASM_CLRP(SMP cpu, ref SPC700.ICacheEntry op)
        {
            *cpu.P &= unchecked((byte)~FLAG_P);
            return 0;
        }

        public static int _ASM_SETP(SMP cpu, ref SPC700.ICacheEntry op)
        {
            *cpu.P |= FLAG_P;
            return 0;
        }

        public static int _ASM_CLRV(SMP cpu, ref SPC700.ICacheEntry op)
        {
            *cpu.P &= unchecked((byte)~(FLAG_V | FLAG_H));
            return 0;
        }

        public static int _ASM_EI(SMP cpu, ref SPC700.ICacheEntry op)
        {
            *cpu.P |= FLAG_I;
            return 0;
        }

        public static int _ASM_DI(SMP cpu, ref SPC700.ICacheEntry op)
        {
            *cpu.P &= unchecked((byte)~FLAG_I);
            return 0;
        }

        public static int _ASM_SLEEP(SMP cpu, ref SPC700.ICacheEntry op)
        {
            cpu.runState->Waiting = true;
            return 0;
        }

        public static int _ASM_STOP(SMP cpu, ref SPC700.ICacheEntry op)
        {
            cpu.runState->Stopped = true;
            return 0;
        }

        //========================================================================================================== Relative Branches
        public static int _ASM_BRA(SMP cpu, ref SPC700.ICacheEntry op)
        {
            return cpu.IPLJump((ushort)(cpu.GPr[PC].u16 + unchecked((sbyte)cpu.instructionBytes[1])));
        }

        public static int _ASM_BEQ(SMP cpu, ref SPC700.ICacheEntry op)
        {
            if ((*cpu.P & FLAG_Z) != 0)
                return cpu.IPLJump((ushort)(cpu.GPr[PC].u16 + unchecked((sbyte)cpu.instructionBytes[1])));
            return 0;
        }

        public static int _ASM_BNE(SMP cpu, ref SPC700.ICacheEntry op)
        {
            if ((*cpu.P & FLAG_Z) == 0)
                return cpu.IPLJump((ushort)(cpu.GPr[PC].u16 + unchecked((sbyte)cpu.instructionBytes[1])));
            return 0;
        }

        public static int _ASM_BCS(SMP cpu, ref SPC700.ICacheEntry op)
        {
            if ((*cpu.P & FLAG_C) != 0)
                return cpu.IPLJump((ushort)(cpu.GPr[PC].u16 + unchecked((sbyte)cpu.instructionBytes[1])));
            return 0;
        }

        public static int _ASM_BCC(SMP cpu, ref SPC700.ICacheEntry op)
        {
            if ((*cpu.P & FLAG_C) == 0)
                return cpu.IPLJump((ushort)(cpu.GPr[PC].u16 + unchecked((sbyte)cpu.instructionBytes[1])));
            return 0;
        }

        public static int _ASM_BMI(SMP cpu, ref SPC700.ICacheEntry op)
        {
            if ((*cpu.P & FLAG_N) != 0)
                return cpu.IPLJump((ushort)(cpu.GPr[PC].u16 + unchecked((sbyte)cpu.instructionBytes[1])));
            return 0;
        }

        public static int _ASM_BPL(SMP cpu, ref SPC700.ICacheEntry op)
        {
            if ((*cpu.P & FLAG_N) == 0)
                return cpu.IPLJump((ushort)(cpu.GPr[PC].u16 + unchecked((sbyte)cpu.instructionBytes[1])));
            return 0;
        }

        public static int _ASM_BVS(SMP cpu, ref SPC700.ICacheEntry op)
        {
            if ((*cpu.P & FLAG_V) != 0)
                return cpu.IPLJump((ushort)(cpu.GPr[PC].u16 + unchecked((sbyte)cpu.instructionBytes[1])));
            return 0;
        }

        public static int _ASM_BVC(SMP cpu, ref SPC700.ICacheEntry op)
        {
            if ((*cpu.P & FLAG_V) == 0)
                return cpu.IPLJump((ushort)(cpu.GPr[PC].u16 + unchecked((sbyte)cpu.instructionBytes[1])));
            return 0;
        }

        //========================================================================================================== Flow Control / Stack
        public static int _ASM_JMP(SMP cpu, ref SPC700.ICacheEntry op)
        {
            ushort address = (ushort)(cpu.instructionBytes[1] | (cpu.instructionBytes[2] << 8));
            if (cpu.runState->Opcode == 0x5F)
            {
                return cpu.IPLJump(address);
            }

            if (cpu.runState->Opcode != 0x1F)
                return UnknownInstruction;

            address += cpu.GPr[X].u8;
            int result = cpu.bus.Read_SMP(cpu, address, TMP, 16);
            if (result != 0)
                return result;

            return cpu.IPLJump(cpu.GPr[TMP].u16);
        }

        public static int _ASM_CALL(SMP cpu, ref SPC700.ICacheEntry op)
        {
            ushort returnAddress = cpu.GPr[PC].u16;
            cpu.GPr[TMP].u8 = (byte)(returnAddress >> 8);
            int result = cpu.bus.Write_SMP(cpu, (ushort)(0x0100 | cpu.GPr[SP].u8--), TMP, 8);
            if (result != 0)
                return result;

            cpu.GPr[TMP].u8 = (byte)returnAddress;
            result = cpu.bus.Write_SMP(cpu, (ushort)(0x0100 | cpu.GPr[SP].u8--), TMP, 8);
            if (result != 0)
                return result;

            return cpu.IPLJump((ushort)(cpu.instructionBytes[1] | (cpu.instructionBytes[2] << 8)));
        }

        public static int _ASM_PCALL(SMP cpu, ref SPC700.ICacheEntry op)
        {
            ushort returnAddress = cpu.GPr[PC].u16;
            cpu.GPr[TMP].u8 = (byte)(returnAddress >> 8);
            int result = cpu.bus.Write_SMP(cpu, (ushort)(0x0100 | cpu.GPr[SP].u8--), TMP, 8);
            if (result != 0)
                return result;

            cpu.GPr[TMP].u8 = (byte)returnAddress;
            result = cpu.bus.Write_SMP(cpu, (ushort)(0x0100 | cpu.GPr[SP].u8--), TMP, 8);
            if (result != 0)
                return result;

            return cpu.IPLJump((ushort)(0xFF00 | cpu.instructionBytes[1]));
        }

        public static int _ASM_RET(SMP cpu, ref SPC700.ICacheEntry op)
        {
            int result = cpu.bus.Read_SMP(cpu, (ushort)(0x0100 | ++cpu.GPr[SP].u8), TMP, 8);
            if (result != 0)
                return result;

            byte low = cpu.GPr[TMP].u8;
            result = cpu.bus.Read_SMP(cpu, (ushort)(0x0100 | ++cpu.GPr[SP].u8), TMP, 8);
            if (result != 0)
                return result;

            return cpu.IPLJump((ushort)(low | (cpu.GPr[TMP].u8 << 8)));
        }

        public static int _ASM_PUSH(SMP cpu, ref SPC700.ICacheEntry op)
        {
            int source = cpu.runState->Opcode switch
            {
                0x2D => A,
                0x4D => X,
                0x6D => Y,
                0x0D => TMP,
                _ => -1
            };

            if (source < 0)
                return UnknownInstruction;

            if (source == TMP)
                cpu.GPr[TMP].u8 = *cpu.P;

            return cpu.bus.Write_SMP(cpu, (ushort)(0x0100 | cpu.GPr[SP].u8--), source, 8);
        }

        public static int _ASM_POP(SMP cpu, ref SPC700.ICacheEntry op)
        {
            int target = cpu.runState->Opcode switch
            {
                0xAE => A,
                0xCE => X,
                0xEE => Y,
                0x8E => TMP,
                _ => -1
            };

            if (target < 0)
                return UnknownInstruction;

            int result = cpu.bus.Read_SMP(cpu, (ushort)(0x0100 | ++cpu.GPr[SP].u8), target, 8);
            if (result != 0)
                return result;

            if (target == TMP)
                *cpu.P = cpu.GPr[TMP].u8;

            return 0;
        }

        //========================================================================================================== Eight-Bit Arithmetic
        //========================================================================================================== Eight-Bit Arithmetic
        public static int _ASM_ADC(SMP cpu, ref SPC700.ICacheEntry op)
        {
            byte opcode = cpu.runState->Opcode;
            byte first = cpu.instructionBytes[1];
            byte second = cpu.instructionBytes[2];
            ushort basePage = (ushort)((*cpu.P & FLAG_P) != 0 ? 0x100 : 0);
            ushort absolute = (ushort)(first | (second << 8));
            ushort address = 0;
            ushort destination = 0;
            int right = first;
            int left = cpu.GPr[A].u8;
            bool readOperand = true;
            bool memoryDestination = false;

            switch (opcode & 0x1F)
            {
                case 0x04:
                    address = (ushort)(basePage | first);
                    break;

                case 0x05:
                    address = absolute;
                    break;

                case 0x06:
                    address = (ushort)(basePage | cpu.GPr[X].u8);
                    break;

                case 0x07:
                {
                    ushort pointer = (ushort)(basePage | (byte)(first + cpu.GPr[X].u8));
                    int result = cpu.bus.Read_SMP(cpu, pointer, TMP, 8);
                    if (result < 0)
                        return result;
                    byte low = cpu.GPr[TMP].u8;
                    result = cpu.bus.Read_SMP(cpu, (ushort)(basePage | (byte)(pointer + 1)), TMP, 8);
                    if (result < 0)
                        return result;
                    address = (ushort)(low | (cpu.GPr[TMP].u8 << 8));
                    break;
                }

                case 0x08:
                    readOperand = false;
                    break;

                case 0x09:
                    address = (ushort)(basePage | first);
                    destination = (ushort)(basePage | second);
                    memoryDestination = true;
                    break;

                case 0x14:
                    address = (ushort)(basePage | (byte)(first + cpu.GPr[X].u8));
                    break;

                case 0x15:
                    address = (ushort)(absolute + cpu.GPr[X].u8);
                    break;

                case 0x16:
                    address = (ushort)(absolute + cpu.GPr[Y].u8);
                    break;

                case 0x17:
                {
                    ushort pointer = (ushort)(basePage | first);
                    int result = cpu.bus.Read_SMP(cpu, pointer, TMP, 8);
                    if (result < 0)
                        return result;
                    byte low = cpu.GPr[TMP].u8;
                    result = cpu.bus.Read_SMP(cpu, (ushort)(basePage | (byte)(first + 1)), TMP, 8);
                    if (result < 0)
                        return result;
                    address = (ushort)((low | (cpu.GPr[TMP].u8 << 8)) + cpu.GPr[Y].u8);
                    break;
                }

                case 0x18:
                    destination = (ushort)(basePage | second);
                    readOperand = false;
                    memoryDestination = true;
                    break;

                case 0x19:
                    address = (ushort)(basePage | cpu.GPr[Y].u8);
                    destination = (ushort)(basePage | cpu.GPr[X].u8);
                    memoryDestination = true;
                    break;

                default:
                    return UnknownInstruction;
            }

            if (readOperand)
            {
                int result = cpu.bus.Read_SMP(cpu, address, TMP, 8);
                if (result < 0)
                    return result;
                right = cpu.GPr[TMP].u8;
            }

            if (memoryDestination)
            {
                int result = cpu.bus.Read_SMP(cpu, destination, DATA, 8);
                if (result < 0)
                    return result;
                left = cpu.GPr[DATA].u8;
            }

            int carry = (*cpu.P & FLAG_C) != 0 ? 1 : 0;
            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z | FLAG_C | FLAG_H | FLAG_V));
            int value = left + right + carry;
            if (value > 0xFF)
                *cpu.P |= FLAG_C;
            if (((left & 15) + (right & 15) + carry) > 15)
                *cpu.P |= FLAG_H;
            if ((~(left ^ right) & (left ^ value) & 0x80) != 0)
                *cpu.P |= FLAG_V;
            if ((value & 0xFF) == 0)
                *cpu.P |= FLAG_Z;
            if ((value & 0x80) != 0)
                *cpu.P |= FLAG_N;

            if (memoryDestination)
            {
                cpu.GPr[DATA].u8 = (byte)value;
                return cpu.bus.Write_SMP(cpu, destination, DATA, 8);
            }

            cpu.GPr[A].u8 = (byte)value;
            return 0;
        }

        public static int _ASM_SBC(SMP cpu, ref SPC700.ICacheEntry op)
        {
            byte opcode = cpu.runState->Opcode;
            byte first = cpu.instructionBytes[1];
            byte second = cpu.instructionBytes[2];
            ushort basePage = (ushort)((*cpu.P & FLAG_P) != 0 ? 0x100 : 0);
            ushort absolute = (ushort)(first | (second << 8));
            ushort address = 0;
            ushort destination = 0;
            int right = first;
            int left = cpu.GPr[A].u8;
            bool readOperand = true;
            bool memoryDestination = false;

            switch (opcode & 0x1F)
            {
                case 0x04:
                    address = (ushort)(basePage | first);
                    break;

                case 0x05:
                    address = absolute;
                    break;

                case 0x06:
                    address = (ushort)(basePage | cpu.GPr[X].u8);
                    break;

                case 0x07:
                {
                    ushort pointer = (ushort)(basePage | (byte)(first + cpu.GPr[X].u8));
                    int result = cpu.bus.Read_SMP(cpu, pointer, TMP, 8);
                    if (result < 0)
                        return result;
                    byte low = cpu.GPr[TMP].u8;
                    result = cpu.bus.Read_SMP(cpu, (ushort)(basePage | (byte)(pointer + 1)), TMP, 8);
                    if (result < 0)
                        return result;
                    address = (ushort)(low | (cpu.GPr[TMP].u8 << 8));
                    break;
                }

                case 0x08:
                    readOperand = false;
                    break;

                case 0x09:
                    address = (ushort)(basePage | first);
                    destination = (ushort)(basePage | second);
                    memoryDestination = true;
                    break;

                case 0x14:
                    address = (ushort)(basePage | (byte)(first + cpu.GPr[X].u8));
                    break;

                case 0x15:
                    address = (ushort)(absolute + cpu.GPr[X].u8);
                    break;

                case 0x16:
                    address = (ushort)(absolute + cpu.GPr[Y].u8);
                    break;

                case 0x17:
                {
                    ushort pointer = (ushort)(basePage | first);
                    int result = cpu.bus.Read_SMP(cpu, pointer, TMP, 8);
                    if (result < 0)
                        return result;
                    byte low = cpu.GPr[TMP].u8;
                    result = cpu.bus.Read_SMP(cpu, (ushort)(basePage | (byte)(first + 1)), TMP, 8);
                    if (result < 0)
                        return result;
                    address = (ushort)((low | (cpu.GPr[TMP].u8 << 8)) + cpu.GPr[Y].u8);
                    break;
                }

                case 0x18:
                    destination = (ushort)(basePage | second);
                    readOperand = false;
                    memoryDestination = true;
                    break;

                case 0x19:
                    address = (ushort)(basePage | cpu.GPr[Y].u8);
                    destination = (ushort)(basePage | cpu.GPr[X].u8);
                    memoryDestination = true;
                    break;

                default:
                    return UnknownInstruction;
            }

            if (readOperand)
            {
                int result = cpu.bus.Read_SMP(cpu, address, TMP, 8);
                if (result < 0)
                    return result;
                right = cpu.GPr[TMP].u8;
            }

            if (memoryDestination)
            {
                int result = cpu.bus.Read_SMP(cpu, destination, DATA, 8);
                if (result < 0)
                    return result;
                left = cpu.GPr[DATA].u8;
            }

            int carry = (*cpu.P & FLAG_C) != 0 ? 1 : 0;
            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z | FLAG_C | FLAG_H | FLAG_V));
            int value = left - right - (1 - carry);
            if (value >= 0)
                *cpu.P |= FLAG_C;
            if ((left & 15) >= (right & 15) + (1 - carry))
                *cpu.P |= FLAG_H;
            if (((left ^ right) & (left ^ value) & 0x80) != 0)
                *cpu.P |= FLAG_V;
            if ((value & 0xFF) == 0)
                *cpu.P |= FLAG_Z;
            if ((value & 0x80) != 0)
                *cpu.P |= FLAG_N;

            if (memoryDestination)
            {
                cpu.GPr[DATA].u8 = (byte)value;
                return cpu.bus.Write_SMP(cpu, destination, DATA, 8);
            }

            cpu.GPr[A].u8 = (byte)value;
            return 0;
        }

        public static int _ASM_CMP(SMP cpu, ref SPC700.ICacheEntry op)
        {
            byte opcode = cpu.runState->Opcode;
            byte first = cpu.instructionBytes[1];
            byte second = cpu.instructionBytes[2];
            ushort basePage = (ushort)((*cpu.P & FLAG_P) != 0 ? 0x100 : 0);
            ushort absolute = (ushort)(first | (second << 8));
            ushort address = 0;
            ushort destination = 0;
            int right = first;
            int left = cpu.GPr[A].u8;
            bool readOperand = true;
            bool memoryDestination = false;

            if (opcode == 0xC8 || opcode == 0x3E || opcode == 0x1E ||
                opcode == 0xAD || opcode == 0x7E || opcode == 0x5E)
            {
                int target = opcode == 0xC8 || opcode == 0x3E || opcode == 0x1E ? X : Y;
                int comparison = first;

                if (opcode == 0x3E || opcode == 0x7E || opcode == 0x1E || opcode == 0x5E)
                {
                    ushort operandAddress = opcode == 0x3E || opcode == 0x7E ?
                        (ushort)(basePage | first) : absolute;
                    int readResult = cpu.bus.Read_SMP(cpu, operandAddress, TMP, 8);
                    if (readResult < 0)
                        return readResult;
                    comparison = cpu.GPr[TMP].u8;
                }

                int difference = cpu.GPr[target].u8 - comparison;
                *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z | FLAG_C));
                if (difference >= 0)
                    *cpu.P |= FLAG_C;
                if ((difference & 0xFF) == 0)
                    *cpu.P |= FLAG_Z;
                if ((difference & 0x80) != 0)
                    *cpu.P |= FLAG_N;
                return 0;
            }

            switch (opcode & 0x1F)
            {
                case 0x04:
                    address = (ushort)(basePage | first);
                    break;

                case 0x05:
                    address = absolute;
                    break;

                case 0x06:
                    address = (ushort)(basePage | cpu.GPr[X].u8);
                    break;

                case 0x07:
                {
                    ushort pointer = (ushort)(basePage | (byte)(first + cpu.GPr[X].u8));
                    int result = cpu.bus.Read_SMP(cpu, pointer, TMP, 8);
                    if (result < 0)
                        return result;
                    byte low = cpu.GPr[TMP].u8;
                    result = cpu.bus.Read_SMP(cpu, (ushort)(basePage | (byte)(pointer + 1)), TMP, 8);
                    if (result < 0)
                        return result;
                    address = (ushort)(low | (cpu.GPr[TMP].u8 << 8));
                    break;
                }

                case 0x08:
                    readOperand = false;
                    break;

                case 0x09:
                    address = (ushort)(basePage | first);
                    destination = (ushort)(basePage | second);
                    memoryDestination = true;
                    break;

                case 0x14:
                    address = (ushort)(basePage | (byte)(first + cpu.GPr[X].u8));
                    break;

                case 0x15:
                    address = (ushort)(absolute + cpu.GPr[X].u8);
                    break;

                case 0x16:
                    address = (ushort)(absolute + cpu.GPr[Y].u8);
                    break;

                case 0x17:
                {
                    ushort pointer = (ushort)(basePage | first);
                    int result = cpu.bus.Read_SMP(cpu, pointer, TMP, 8);
                    if (result < 0)
                        return result;
                    byte low = cpu.GPr[TMP].u8;
                    result = cpu.bus.Read_SMP(cpu, (ushort)(basePage | (byte)(first + 1)), TMP, 8);
                    if (result < 0)
                        return result;
                    address = (ushort)((low | (cpu.GPr[TMP].u8 << 8)) + cpu.GPr[Y].u8);
                    break;
                }

                case 0x18:
                    destination = (ushort)(basePage | second);
                    readOperand = false;
                    memoryDestination = true;
                    break;

                case 0x19:
                    address = (ushort)(basePage | cpu.GPr[Y].u8);
                    destination = (ushort)(basePage | cpu.GPr[X].u8);
                    memoryDestination = true;
                    break;

                default:
                    return UnknownInstruction;
            }

            if (readOperand)
            {
                int result = cpu.bus.Read_SMP(cpu, address, TMP, 8);
                if (result < 0)
                    return result;
                right = cpu.GPr[TMP].u8;
            }

            if (memoryDestination)
            {
                int result = cpu.bus.Read_SMP(cpu, destination, DATA, 8);
                if (result < 0)
                    return result;
                left = cpu.GPr[DATA].u8;
            }

            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z | FLAG_C));
            int value = left - right;
            if (value >= 0)
                *cpu.P |= FLAG_C;
            if ((value & 0xFF) == 0)
                *cpu.P |= FLAG_Z;
            if ((value & 0x80) != 0)
                *cpu.P |= FLAG_N;

            return 0;
        }

        public static int _ASM_AND(SMP cpu, ref SPC700.ICacheEntry op)
        {
            byte opcode = cpu.runState->Opcode;
            byte first = cpu.instructionBytes[1];
            byte second = cpu.instructionBytes[2];
            ushort basePage = (ushort)((*cpu.P & FLAG_P) != 0 ? 0x100 : 0);
            ushort absolute = (ushort)(first | (second << 8));
            ushort address = 0;
            ushort destination = 0;
            int right = first;
            int left = cpu.GPr[A].u8;
            bool readOperand = true;
            bool memoryDestination = false;

            switch (opcode & 0x1F)
            {
                case 0x04:
                    address = (ushort)(basePage | first);
                    break;

                case 0x05:
                    address = absolute;
                    break;

                case 0x06:
                    address = (ushort)(basePage | cpu.GPr[X].u8);
                    break;

                case 0x07:
                {
                    ushort pointer = (ushort)(basePage | (byte)(first + cpu.GPr[X].u8));
                    int result = cpu.bus.Read_SMP(cpu, pointer, TMP, 8);
                    if (result < 0)
                        return result;
                    byte low = cpu.GPr[TMP].u8;
                    result = cpu.bus.Read_SMP(cpu, (ushort)(basePage | (byte)(pointer + 1)), TMP, 8);
                    if (result < 0)
                        return result;
                    address = (ushort)(low | (cpu.GPr[TMP].u8 << 8));
                    break;
                }

                case 0x08:
                    readOperand = false;
                    break;

                case 0x09:
                    address = (ushort)(basePage | first);
                    destination = (ushort)(basePage | second);
                    memoryDestination = true;
                    break;

                case 0x14:
                    address = (ushort)(basePage | (byte)(first + cpu.GPr[X].u8));
                    break;

                case 0x15:
                    address = (ushort)(absolute + cpu.GPr[X].u8);
                    break;

                case 0x16:
                    address = (ushort)(absolute + cpu.GPr[Y].u8);
                    break;

                case 0x17:
                {
                    ushort pointer = (ushort)(basePage | first);
                    int result = cpu.bus.Read_SMP(cpu, pointer, TMP, 8);
                    if (result < 0)
                        return result;
                    byte low = cpu.GPr[TMP].u8;
                    result = cpu.bus.Read_SMP(cpu, (ushort)(basePage | (byte)(first + 1)), TMP, 8);
                    if (result < 0)
                        return result;
                    address = (ushort)((low | (cpu.GPr[TMP].u8 << 8)) + cpu.GPr[Y].u8);
                    break;
                }

                case 0x18:
                    destination = (ushort)(basePage | second);
                    readOperand = false;
                    memoryDestination = true;
                    break;

                case 0x19:
                    address = (ushort)(basePage | cpu.GPr[Y].u8);
                    destination = (ushort)(basePage | cpu.GPr[X].u8);
                    memoryDestination = true;
                    break;

                default:
                    return UnknownInstruction;
            }

            if (readOperand)
            {
                int result = cpu.bus.Read_SMP(cpu, address, TMP, 8);
                if (result < 0)
                    return result;
                right = cpu.GPr[TMP].u8;
            }

            if (memoryDestination)
            {
                int result = cpu.bus.Read_SMP(cpu, destination, DATA, 8);
                if (result < 0)
                    return result;
                left = cpu.GPr[DATA].u8;
            }

            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z));
            int value = left & right;
            if ((value & 0xFF) == 0)
                *cpu.P |= FLAG_Z;
            if ((value & 0x80) != 0)
                *cpu.P |= FLAG_N;

            if (memoryDestination)
            {
                cpu.GPr[DATA].u8 = (byte)value;
                return cpu.bus.Write_SMP(cpu, destination, DATA, 8);
            }

            cpu.GPr[A].u8 = (byte)value;
            return 0;
        }

        public static int _ASM_OR(SMP cpu, ref SPC700.ICacheEntry op)
        {
            byte opcode = cpu.runState->Opcode;
            byte first = cpu.instructionBytes[1];
            byte second = cpu.instructionBytes[2];
            ushort basePage = (ushort)((*cpu.P & FLAG_P) != 0 ? 0x100 : 0);
            ushort absolute = (ushort)(first | (second << 8));
            ushort address = 0;
            ushort destination = 0;
            int right = first;
            int left = cpu.GPr[A].u8;
            bool readOperand = true;
            bool memoryDestination = false;

            switch (opcode & 0x1F)
            {
                case 0x04:
                    address = (ushort)(basePage | first);
                    break;

                case 0x05:
                    address = absolute;
                    break;

                case 0x06:
                    address = (ushort)(basePage | cpu.GPr[X].u8);
                    break;

                case 0x07:
                {
                    ushort pointer = (ushort)(basePage | (byte)(first + cpu.GPr[X].u8));
                    int result = cpu.bus.Read_SMP(cpu, pointer, TMP, 8);
                    if (result < 0)
                        return result;
                    byte low = cpu.GPr[TMP].u8;
                    result = cpu.bus.Read_SMP(cpu, (ushort)(basePage | (byte)(pointer + 1)), TMP, 8);
                    if (result < 0)
                        return result;
                    address = (ushort)(low | (cpu.GPr[TMP].u8 << 8));
                    break;
                }

                case 0x08:
                    readOperand = false;
                    break;

                case 0x09:
                    address = (ushort)(basePage | first);
                    destination = (ushort)(basePage | second);
                    memoryDestination = true;
                    break;

                case 0x14:
                    address = (ushort)(basePage | (byte)(first + cpu.GPr[X].u8));
                    break;

                case 0x15:
                    address = (ushort)(absolute + cpu.GPr[X].u8);
                    break;

                case 0x16:
                    address = (ushort)(absolute + cpu.GPr[Y].u8);
                    break;

                case 0x17:
                {
                    ushort pointer = (ushort)(basePage | first);
                    int result = cpu.bus.Read_SMP(cpu, pointer, TMP, 8);
                    if (result < 0)
                        return result;
                    byte low = cpu.GPr[TMP].u8;
                    result = cpu.bus.Read_SMP(cpu, (ushort)(basePage | (byte)(first + 1)), TMP, 8);
                    if (result < 0)
                        return result;
                    address = (ushort)((low | (cpu.GPr[TMP].u8 << 8)) + cpu.GPr[Y].u8);
                    break;
                }

                case 0x18:
                    destination = (ushort)(basePage | second);
                    readOperand = false;
                    memoryDestination = true;
                    break;

                case 0x19:
                    address = (ushort)(basePage | cpu.GPr[Y].u8);
                    destination = (ushort)(basePage | cpu.GPr[X].u8);
                    memoryDestination = true;
                    break;

                default:
                    return UnknownInstruction;
            }

            if (readOperand)
            {
                int result = cpu.bus.Read_SMP(cpu, address, TMP, 8);
                if (result < 0)
                    return result;
                right = cpu.GPr[TMP].u8;
            }

            if (memoryDestination)
            {
                int result = cpu.bus.Read_SMP(cpu, destination, DATA, 8);
                if (result < 0)
                    return result;
                left = cpu.GPr[DATA].u8;
            }

            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z));
            int value = left | right;
            if ((value & 0xFF) == 0)
                *cpu.P |= FLAG_Z;
            if ((value & 0x80) != 0)
                *cpu.P |= FLAG_N;

            if (memoryDestination)
            {
                cpu.GPr[DATA].u8 = (byte)value;
                return cpu.bus.Write_SMP(cpu, destination, DATA, 8);
            }

            cpu.GPr[A].u8 = (byte)value;
            return 0;
        }

        public static int _ASM_EOR(SMP cpu, ref SPC700.ICacheEntry op)
        {
            byte opcode = cpu.runState->Opcode;
            byte first = cpu.instructionBytes[1];
            byte second = cpu.instructionBytes[2];
            ushort basePage = (ushort)((*cpu.P & FLAG_P) != 0 ? 0x100 : 0);
            ushort absolute = (ushort)(first | (second << 8));
            ushort address = 0;
            ushort destination = 0;
            int right = first;
            int left = cpu.GPr[A].u8;
            bool readOperand = true;
            bool memoryDestination = false;

            switch (opcode & 0x1F)
            {
                case 0x04:
                    address = (ushort)(basePage | first);
                    break;

                case 0x05:
                    address = absolute;
                    break;

                case 0x06:
                    address = (ushort)(basePage | cpu.GPr[X].u8);
                    break;

                case 0x07:
                {
                    ushort pointer = (ushort)(basePage | (byte)(first + cpu.GPr[X].u8));
                    int result = cpu.bus.Read_SMP(cpu, pointer, TMP, 8);
                    if (result < 0)
                        return result;
                    byte low = cpu.GPr[TMP].u8;
                    result = cpu.bus.Read_SMP(cpu, (ushort)(basePage | (byte)(pointer + 1)), TMP, 8);
                    if (result < 0)
                        return result;
                    address = (ushort)(low | (cpu.GPr[TMP].u8 << 8));
                    break;
                }

                case 0x08:
                    readOperand = false;
                    break;

                case 0x09:
                    address = (ushort)(basePage | first);
                    destination = (ushort)(basePage | second);
                    memoryDestination = true;
                    break;

                case 0x14:
                    address = (ushort)(basePage | (byte)(first + cpu.GPr[X].u8));
                    break;

                case 0x15:
                    address = (ushort)(absolute + cpu.GPr[X].u8);
                    break;

                case 0x16:
                    address = (ushort)(absolute + cpu.GPr[Y].u8);
                    break;

                case 0x17:
                {
                    ushort pointer = (ushort)(basePage | first);
                    int result = cpu.bus.Read_SMP(cpu, pointer, TMP, 8);
                    if (result < 0)
                        return result;
                    byte low = cpu.GPr[TMP].u8;
                    result = cpu.bus.Read_SMP(cpu, (ushort)(basePage | (byte)(first + 1)), TMP, 8);
                    if (result < 0)
                        return result;
                    address = (ushort)((low | (cpu.GPr[TMP].u8 << 8)) + cpu.GPr[Y].u8);
                    break;
                }

                case 0x18:
                    destination = (ushort)(basePage | second);
                    readOperand = false;
                    memoryDestination = true;
                    break;

                case 0x19:
                    address = (ushort)(basePage | cpu.GPr[Y].u8);
                    destination = (ushort)(basePage | cpu.GPr[X].u8);
                    memoryDestination = true;
                    break;

                default:
                    return UnknownInstruction;
            }

            if (readOperand)
            {
                int result = cpu.bus.Read_SMP(cpu, address, TMP, 8);
                if (result < 0)
                    return result;
                right = cpu.GPr[TMP].u8;
            }

            if (memoryDestination)
            {
                int result = cpu.bus.Read_SMP(cpu, destination, DATA, 8);
                if (result < 0)
                    return result;
                left = cpu.GPr[DATA].u8;
            }

            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z));
            int value = left ^ right;
            if ((value & 0xFF) == 0)
                *cpu.P |= FLAG_Z;
            if ((value & 0x80) != 0)
                *cpu.P |= FLAG_N;

            if (memoryDestination)
            {
                cpu.GPr[DATA].u8 = (byte)value;
                return cpu.bus.Write_SMP(cpu, destination, DATA, 8);
            }

            cpu.GPr[A].u8 = (byte)value;
            return 0;
        }

        public static int _ASM_INC(SMP cpu, ref SPC700.ICacheEntry op)
        {
            byte opcode = cpu.runState->Opcode;
            byte first = cpu.instructionBytes[1];
            ushort page = (ushort)(((*cpu.P & FLAG_P) != 0 ? 0x100 : 0) | first);
            ushort address = 0;
            int target;
            bool memory = false;

            switch (opcode)
            {
                case 0xBC:
                    target = A;
                    break;

                case 0x3D:
                    target = X;
                    break;

                case 0xFC:
                    target = Y;
                    break;

                case 0xAB:
                    target = TMP;
                    address = page;
                    memory = true;
                    break;

                case 0xBB:
                    target = TMP;
                    address = (ushort)((page & 0xFF00) | (byte)(first + cpu.GPr[X].u8));
                    memory = true;
                    break;

                case 0xAC:
                    target = TMP;
                    address = (ushort)(first | (cpu.instructionBytes[2] << 8));
                    memory = true;
                    break;

                default:
                    return UnknownInstruction;
            }

            if (memory)
            {
                int result = cpu.bus.Read_SMP(cpu, address, TMP, 8);
                if (result != 0)
                    return result;
            }

            cpu.GPr[target].u8++;
            byte value = cpu.GPr[target].u8;
            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z));

            if (value == 0)
                *cpu.P |= FLAG_Z;

            if ((value & 0x80) != 0)
                *cpu.P |= FLAG_N;

            if (memory)
                return cpu.bus.Write_SMP(cpu, address, TMP, 8);

            return 0;
        }

        public static int _ASM_DEC(SMP cpu, ref SPC700.ICacheEntry op)
        {
            byte opcode = cpu.runState->Opcode;
            byte first = cpu.instructionBytes[1];
            ushort page = (ushort)(((*cpu.P & FLAG_P) != 0 ? 0x100 : 0) | first);
            ushort address = 0;
            int target;
            bool memory = false;

            switch (opcode)
            {
                case 0x9C:
                    target = A;
                    break;

                case 0x1D:
                    target = X;
                    break;

                case 0xDC:
                    target = Y;
                    break;

                case 0x8B:
                    target = TMP;
                    address = page;
                    memory = true;
                    break;

                case 0x9B:
                    target = TMP;
                    address = (ushort)((page & 0xFF00) | (byte)(first + cpu.GPr[X].u8));
                    memory = true;
                    break;

                case 0x8C:
                    target = TMP;
                    address = (ushort)(first | (cpu.instructionBytes[2] << 8));
                    memory = true;
                    break;

                default:
                    return UnknownInstruction;
            }

            if (memory)
            {
                int result = cpu.bus.Read_SMP(cpu, address, TMP, 8);
                if (result != 0)
                    return result;
            }

            cpu.GPr[target].u8--;
            byte value = cpu.GPr[target].u8;
            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z));

            if (value == 0)
                *cpu.P |= FLAG_Z;

            if ((value & 0x80) != 0)
                *cpu.P |= FLAG_N;

            if (memory)
                return cpu.bus.Write_SMP(cpu, address, TMP, 8);

            return 0;
        }
          //========================================================================================================== YA Arithmetic
        public static int _ASM_MUL(SMP cpu, ref SPC700.ICacheEntry op)
        {
            ushort product = (ushort)(cpu.GPr[A].u8 * cpu.GPr[Y].u8);
            cpu.GPr[A].u8 = (byte)product;
            cpu.GPr[Y].u8 = (byte)(product >> 8);

            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z));
            if (cpu.GPr[Y].u8 == 0)
                *cpu.P |= FLAG_Z;
            if ((cpu.GPr[Y].u8 & 0x80) != 0)
                *cpu.P |= FLAG_N;


            return 0;
        }

        public static int _ASM_DIV(SMP cpu, ref SPC700.ICacheEntry op)
        {
            int a = cpu.GPr[A].u8;
            int x = cpu.GPr[X].u8;
            int y = cpu.GPr[Y].u8;
            int dividend = (y << 8) | a;
            int quotient;
            int remainder;

            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_V | FLAG_H | FLAG_Z));
            if (y >= x)
                *cpu.P |= FLAG_V;
            if ((y & 0x0F) >= (x & 0x0F))
                *cpu.P |= FLAG_H;

            if (y < x * 2)
            {
                quotient = dividend / x;
                remainder = dividend % x;
            }
            else
            {
                quotient = 255 - ((dividend - (x << 9)) / (256 - x));
                remainder = x + ((dividend - (x << 9)) % (256 - x));
            }

            cpu.GPr[A].u8 = (byte)quotient;
            cpu.GPr[Y].u8 = (byte)remainder;
            if (cpu.GPr[A].u8 == 0)
                *cpu.P |= FLAG_Z;
            if ((cpu.GPr[A].u8 & 0x80) != 0)
                *cpu.P |= FLAG_N;


            return 0;
        }

        public static int _ASM_ADDW(SMP cpu, ref SPC700.ICacheEntry op)
        {
            ushort page = (ushort)(((*cpu.P & FLAG_P) != 0 ? 0x100 : 0) | cpu.instructionBytes[1]);
            ushort next = (ushort)((page & 0xFF00) | (byte)(page + 1));
            int result = cpu.bus.Read_SMP(cpu, page, TMP, 8);
            if (result < 0)
                return result;
            result = cpu.bus.Read_SMP(cpu, next, DATA, 8);
            if (result < 0)
                return result;

            int left = cpu.GPr[A].u8 | (cpu.GPr[Y].u8 << 8);
            int right = cpu.GPr[TMP].u8 | (cpu.GPr[DATA].u8 << 8);
            int sum = left + right;
            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_V | FLAG_H | FLAG_Z | FLAG_C));
            if (sum > 0xFFFF)
                *cpu.P |= FLAG_C;
            if (((left & 0x0FFF) + (right & 0x0FFF)) > 0x0FFF)
                *cpu.P |= FLAG_H;
            if (((~(left ^ right)) & (left ^ sum) & 0x8000) != 0)
                *cpu.P |= FLAG_V;
            if ((sum & 0xFFFF) == 0)
                *cpu.P |= FLAG_Z;
            if ((sum & 0x8000) != 0)
                *cpu.P |= FLAG_N;

            cpu.GPr[A].u8 = (byte)sum;
            cpu.GPr[Y].u8 = (byte)(sum >> 8);
            return 0;
        }

        public static int _ASM_SUBW(SMP cpu, ref SPC700.ICacheEntry op)
        {
            ushort page = (ushort)(((*cpu.P & FLAG_P) != 0 ? 0x100 : 0) | cpu.instructionBytes[1]);
            ushort next = (ushort)((page & 0xFF00) | (byte)(page + 1));
            int result = cpu.bus.Read_SMP(cpu, page, TMP, 8);
            if (result < 0)
                return result;
            result = cpu.bus.Read_SMP(cpu, next, DATA, 8);
            if (result < 0)
                return result;

            int left = cpu.GPr[A].u8 | (cpu.GPr[Y].u8 << 8);
            int right = cpu.GPr[TMP].u8 | (cpu.GPr[DATA].u8 << 8);
            int difference = left - right;
            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_V | FLAG_H | FLAG_Z | FLAG_C));
            if (difference >= 0)
                *cpu.P |= FLAG_C;
            if ((left & 0x0FFF) >= (right & 0x0FFF))
                *cpu.P |= FLAG_H;
            if (((left ^ right) & (left ^ difference) & 0x8000) != 0)
                *cpu.P |= FLAG_V;
            if ((difference & 0xFFFF) == 0)
                *cpu.P |= FLAG_Z;
            if ((difference & 0x8000) != 0)
                *cpu.P |= FLAG_N;

            cpu.GPr[A].u8 = (byte)difference;
            cpu.GPr[Y].u8 = (byte)(difference >> 8);
            return 0;
        }

        public static int _ASM_CMPW(SMP cpu, ref SPC700.ICacheEntry op)
        {
            ushort page = (ushort)(((*cpu.P & FLAG_P) != 0 ? 0x100 : 0) | cpu.instructionBytes[1]);
            ushort next = (ushort)((page & 0xFF00) | (byte)(page + 1));
            int result = cpu.bus.Read_SMP(cpu, page, TMP, 8);
            if (result < 0)
                return result;
            result = cpu.bus.Read_SMP(cpu, next, DATA, 8);
            if (result < 0)
                return result;

            int left = cpu.GPr[A].u8 | (cpu.GPr[Y].u8 << 8);
            int right = cpu.GPr[TMP].u8 | (cpu.GPr[DATA].u8 << 8);
            int difference = left - right;
            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z | FLAG_C));
            if (difference >= 0)
                *cpu.P |= FLAG_C;
            if ((difference & 0xFFFF) == 0)
                *cpu.P |= FLAG_Z;
            if ((difference & 0x8000) != 0)
                *cpu.P |= FLAG_N;
            return 0;
        }

        public static int _ASM_INCW(SMP cpu, ref SPC700.ICacheEntry op)
        {
            ushort page = (ushort)(((*cpu.P & FLAG_P) != 0 ? 0x100 : 0) | cpu.instructionBytes[1]);
            ushort next = (ushort)((page & 0xFF00) | (byte)(page + 1));
            int result = cpu.bus.Read_SMP(cpu, page, TMP, 8);
            if (result < 0)
                return result;
            result = cpu.bus.Read_SMP(cpu, next, DATA, 8);
            if (result < 0)
                return result;

            ushort value = (ushort)((cpu.GPr[TMP].u8 | (cpu.GPr[DATA].u8 << 8)) + 1);
            cpu.GPr[TMP].u8 = (byte)value;
            cpu.GPr[DATA].u8 = (byte)(value >> 8);
            result = cpu.bus.Write_SMP(cpu, page, TMP, 8);
            if (result < 0)
                return result;
            result = cpu.bus.Write_SMP(cpu, next, DATA, 8);
            if (result < 0)
                return result;

            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z));
            if (value == 0)
                *cpu.P |= FLAG_Z;
            if ((value & 0x8000) != 0)
                *cpu.P |= FLAG_N;
            return 0;
        }

        public static int _ASM_DECW(SMP cpu, ref SPC700.ICacheEntry op)
        {
            ushort page = (ushort)(((*cpu.P & FLAG_P) != 0 ? 0x100 : 0) | cpu.instructionBytes[1]);
            ushort next = (ushort)((page & 0xFF00) | (byte)(page + 1));
            int result = cpu.bus.Read_SMP(cpu, page, TMP, 8);
            if (result < 0)
                return result;
            result = cpu.bus.Read_SMP(cpu, next, DATA, 8);
            if (result < 0)
                return result;

            ushort value = (ushort)((cpu.GPr[TMP].u8 | (cpu.GPr[DATA].u8 << 8)) - 1);
            cpu.GPr[TMP].u8 = (byte)value;
            cpu.GPr[DATA].u8 = (byte)(value >> 8);
            result = cpu.bus.Write_SMP(cpu, page, TMP, 8);
            if (result < 0)
                return result;
            result = cpu.bus.Write_SMP(cpu, next, DATA, 8);
            if (result < 0)
                return result;

            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z));
            if (value == 0)
                *cpu.P |= FLAG_Z;
            if ((value & 0x8000) != 0)
                *cpu.P |= FLAG_N;
            return 0;
        }

        //========================================================================================================== Decimal / Nibble Operations
        public static int _ASM_DAA(SMP cpu, ref SPC700.ICacheEntry op)
        {
            int value = cpu.GPr[A].u8;
            if (value > 0x99 || (*cpu.P & FLAG_C) != 0)
            {
                value += 0x60;
                *cpu.P |= FLAG_C;
            }
            if ((value & 0x0F) > 9 || (*cpu.P & FLAG_H) != 0)
                value += 0x06;

            cpu.GPr[A].u8 = (byte)value;
            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z));
            if (cpu.GPr[A].u8 == 0)
                *cpu.P |= FLAG_Z;
            if ((cpu.GPr[A].u8 & 0x80) != 0)
                *cpu.P |= FLAG_N;
            return 0;
        }

        public static int _ASM_DAS(SMP cpu, ref SPC700.ICacheEntry op)
        {
            int value = cpu.GPr[A].u8;
            if (value > 0x99 || (*cpu.P & FLAG_C) == 0)
            {
                value -= 0x60;
                *cpu.P &= unchecked((byte)~FLAG_C);
            }
            if ((value & 0x0F) > 9 || (*cpu.P & FLAG_H) == 0)
                value -= 0x06;

            cpu.GPr[A].u8 = (byte)value;
            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z));
            if (cpu.GPr[A].u8 == 0)
                *cpu.P |= FLAG_Z;
            if ((cpu.GPr[A].u8 & 0x80) != 0)
                *cpu.P |= FLAG_N;
            return 0;
        }

        public static int _ASM_XCN(SMP cpu, ref SPC700.ICacheEntry op)
        {
            byte value = cpu.GPr[A].u8;
            cpu.GPr[A].u8 = (byte)((value >> 4) | (value << 4));
            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z));
            if (cpu.GPr[A].u8 == 0)
                *cpu.P |= FLAG_Z;
            if ((cpu.GPr[A].u8 & 0x80) != 0)
                *cpu.P |= FLAG_N;
            return 0;
        }

        //========================================================================================================== Bit Branches
        public static int _ASM_BBS(SMP cpu, ref SPC700.ICacheEntry op)
        {
            ushort address = (ushort)(((*cpu.P & FLAG_P) != 0 ? 0x100 : 0) | cpu.instructionBytes[1]);
            int result = cpu.bus.Read_SMP(cpu, address, TMP, 8);
            if (result < 0)
                return result;

            byte bit = (byte)(1 << (cpu.runState->Opcode >> 5));
            if ((cpu.GPr[TMP].u8 & bit) != 0)
                return cpu.IPLJump((ushort)(cpu.GPr[PC].u16 + unchecked((sbyte)cpu.instructionBytes[2])));
            return 0;
        }

        public static int _ASM_BBC(SMP cpu, ref SPC700.ICacheEntry op)
        {
            ushort address = (ushort)(((*cpu.P & FLAG_P) != 0 ? 0x100 : 0) | cpu.instructionBytes[1]);
            int result = cpu.bus.Read_SMP(cpu, address, TMP, 8);
            if (result < 0)
                return result;

            byte bit = (byte)(1 << (cpu.runState->Opcode >> 5));
            if ((cpu.GPr[TMP].u8 & bit) == 0)
                return cpu.IPLJump((ushort)(cpu.GPr[PC].u16 + unchecked((sbyte)cpu.instructionBytes[2])));
            return 0;
        }

        public static int _ASM_CBNE(SMP cpu, ref SPC700.ICacheEntry op)
        {
            byte operand = cpu.instructionBytes[1];
            if (cpu.runState->Opcode == 0xDE)
                operand += cpu.GPr[X].u8;

            ushort address = (ushort)(((*cpu.P & FLAG_P) != 0 ? 0x100 : 0) | operand);
            int result = cpu.bus.Read_SMP(cpu, address, TMP, 8);
            if (result < 0)
                return result;

            if (cpu.GPr[A].u8 != cpu.GPr[TMP].u8)
                return cpu.IPLJump((ushort)(cpu.GPr[PC].u16 + unchecked((sbyte)cpu.instructionBytes[2])));
            return 0;
        }

        public static int _ASM_DBNZ(SMP cpu, ref SPC700.ICacheEntry op)
        {
            if (cpu.runState->Opcode == 0xFE)
            {
                cpu.GPr[Y].u8--;
                if (cpu.GPr[Y].u8 != 0)
                    return cpu.IPLJump((ushort)(cpu.GPr[PC].u16 + unchecked((sbyte)cpu.instructionBytes[1])));
                return 0;
            }

            ushort address = (ushort)(((*cpu.P & FLAG_P) != 0 ? 0x100 : 0) | cpu.instructionBytes[1]);
            int result = cpu.bus.Read_SMP(cpu, address, TMP, 8);
            if (result < 0)
                return result;
            cpu.GPr[TMP].u8--;
            result = cpu.bus.Write_SMP(cpu, address, TMP, 8);
            if (result < 0)
                return result;
            if (cpu.GPr[TMP].u8 != 0)
                return cpu.IPLJump((ushort)(cpu.GPr[PC].u16 + unchecked((sbyte)cpu.instructionBytes[2])));
            return 0;
        }

        //========================================================================================================== Interrupt / Calls
        public static int _ASM_TCALL(SMP cpu, ref SPC700.ICacheEntry op)
        {
            ushort returnAddress = cpu.GPr[PC].u16;
            cpu.GPr[TMP].u8 = (byte)(returnAddress >> 8);
            int result = cpu.bus.Write_SMP(cpu, (ushort)(0x0100 | cpu.GPr[SP].u8--), TMP, 8);
            if (result < 0)
                return result;
            cpu.GPr[TMP].u8 = (byte)returnAddress;
            result = cpu.bus.Write_SMP(cpu, (ushort)(0x0100 | cpu.GPr[SP].u8--), TMP, 8);
            if (result < 0)
                return result;

            ushort vector = (ushort)(0xFFDE - ((cpu.runState->Opcode >> 4) << 1));
            result = cpu.bus.Read_SMP(cpu, vector, TMP, 16);
            if (result < 0)
                return result;
            return cpu.IPLJump(cpu.GPr[TMP].u16);
        }

        public static int _ASM_BRK(SMP cpu, ref SPC700.ICacheEntry op)
        {
            ushort returnAddress = cpu.GPr[PC].u16;
            cpu.GPr[TMP].u8 = (byte)(returnAddress >> 8);
            int result = cpu.bus.Write_SMP(cpu, (ushort)(0x0100 | cpu.GPr[SP].u8--), TMP, 8);
            if (result < 0)
                return result;
            cpu.GPr[TMP].u8 = (byte)returnAddress;
            result = cpu.bus.Write_SMP(cpu, (ushort)(0x0100 | cpu.GPr[SP].u8--), TMP, 8);
            if (result < 0)
                return result;
            cpu.GPr[TMP].u8 = *cpu.P;
            result = cpu.bus.Write_SMP(cpu, (ushort)(0x0100 | cpu.GPr[SP].u8--), TMP, 8);
            if (result < 0)
                return result;

            *cpu.P = (byte)((*cpu.P | FLAG_B) & ~FLAG_I);
            result = cpu.bus.Read_SMP(cpu, 0xFFDE, TMP, 16);
            if (result < 0)
                return result;
            return cpu.IPLJump(cpu.GPr[TMP].u16);
        }

        public static int _ASM_RETI(SMP cpu, ref SPC700.ICacheEntry op)
        {
            int result = cpu.bus.Read_SMP(cpu, (ushort)(0x0100 | ++cpu.GPr[SP].u8), TMP, 8);
            if (result < 0)
                return result;
            *cpu.P = cpu.GPr[TMP].u8;
            result = cpu.bus.Read_SMP(cpu, (ushort)(0x0100 | ++cpu.GPr[SP].u8), TMP, 8);
            if (result < 0)
                return result;
            byte low = cpu.GPr[TMP].u8;
            result = cpu.bus.Read_SMP(cpu, (ushort)(0x0100 | ++cpu.GPr[SP].u8), TMP, 8);
            if (result < 0)
                return result;
            return cpu.IPLJump((ushort)(low | (cpu.GPr[TMP].u8 << 8)));
        }

        //========================================================================================================== Bit Manipulation
        public static int _ASM_SET1(SMP cpu, ref SPC700.ICacheEntry op)
        {
            ushort address = (ushort)(((*cpu.P & FLAG_P) != 0 ? 0x100 : 0) | cpu.instructionBytes[1]);
            int result = cpu.bus.Read_SMP(cpu, address, TMP, 8);
            if (result < 0)
                return result;
            cpu.GPr[TMP].u8 |= (byte)(1 << (cpu.runState->Opcode >> 5));
            return cpu.bus.Write_SMP(cpu, address, TMP, 8);
        }

        public static int _ASM_CLR1(SMP cpu, ref SPC700.ICacheEntry op)
        {
            ushort address = (ushort)(((*cpu.P & FLAG_P) != 0 ? 0x100 : 0) | cpu.instructionBytes[1]);
            int result = cpu.bus.Read_SMP(cpu, address, TMP, 8);
            if (result < 0)
                return result;
            cpu.GPr[TMP].u8 &= (byte)~(1 << (cpu.runState->Opcode >> 5));
            return cpu.bus.Write_SMP(cpu, address, TMP, 8);
        }

        public static int _ASM_TSET1(SMP cpu, ref SPC700.ICacheEntry op)
        {
            ushort address = (ushort)(cpu.instructionBytes[1] | (cpu.instructionBytes[2] << 8));
            int result = cpu.bus.Read_SMP(cpu, address, TMP, 8);
            if (result < 0)
                return result;

            int difference = cpu.GPr[A].u8 - cpu.GPr[TMP].u8;
            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z));
            if ((difference & 0xFF) == 0)
                *cpu.P |= FLAG_Z;
            if ((difference & 0x80) != 0)
                *cpu.P |= FLAG_N;
            cpu.GPr[TMP].u8 |= cpu.GPr[A].u8;
            return cpu.bus.Write_SMP(cpu, address, TMP, 8);
        }

        public static int _ASM_TCLR1(SMP cpu, ref SPC700.ICacheEntry op)
        {
            ushort address = (ushort)(cpu.instructionBytes[1] | (cpu.instructionBytes[2] << 8));
            int result = cpu.bus.Read_SMP(cpu, address, TMP, 8);
            if (result < 0)
                return result;

            int difference = cpu.GPr[A].u8 - cpu.GPr[TMP].u8;
            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z));
            if ((difference & 0xFF) == 0)
                *cpu.P |= FLAG_Z;
            if ((difference & 0x80) != 0)
                *cpu.P |= FLAG_N;
            cpu.GPr[TMP].u8 &= (byte)~cpu.GPr[A].u8;
            return cpu.bus.Write_SMP(cpu, address, TMP, 8);
        }

        public static int _ASM_MOV1(SMP cpu, ref SPC700.ICacheEntry op)
        {
            ushort encoded = (ushort)(cpu.instructionBytes[1] | (cpu.instructionBytes[2] << 8));
            ushort address = (ushort)(encoded & 0x1FFF);
            byte mask = (byte)(1 << (encoded >> 13));
            int result = cpu.bus.Read_SMP(cpu, address, TMP, 8);
            if (result < 0)
                return result;

            if (cpu.runState->Opcode == 0xAA)
            {
                *cpu.P = (byte)((*cpu.P & ~FLAG_C) | ((cpu.GPr[TMP].u8 & mask) != 0 ? FLAG_C : 0));
                return 0;
            }

            if ((*cpu.P & FLAG_C) != 0)
                cpu.GPr[TMP].u8 |= mask;
            else
                cpu.GPr[TMP].u8 &= (byte)~mask;
            return cpu.bus.Write_SMP(cpu, address, TMP, 8);
        }

        public static int _ASM_NOT1(SMP cpu, ref SPC700.ICacheEntry op)
        {
            ushort encoded = (ushort)(cpu.instructionBytes[1] | (cpu.instructionBytes[2] << 8));
            ushort address = (ushort)(encoded & 0x1FFF);
            byte mask = (byte)(1 << (encoded >> 13));
            int result = cpu.bus.Read_SMP(cpu, address, TMP, 8);
            if (result < 0)
                return result;
            cpu.GPr[TMP].u8 ^= mask;
            return cpu.bus.Write_SMP(cpu, address, TMP, 8);
        }

        public static int _ASM_AND1(SMP cpu, ref SPC700.ICacheEntry op)
        {
            ushort encoded = (ushort)(cpu.instructionBytes[1] | (cpu.instructionBytes[2] << 8));
            ushort address = (ushort)(encoded & 0x1FFF);
            byte mask = (byte)(1 << (encoded >> 13));
            int result = cpu.bus.Read_SMP(cpu, address, TMP, 8);
            if (result < 0)
                return result;

            bool bit = (cpu.GPr[TMP].u8 & mask) != 0;
            if (cpu.runState->Opcode == 0x6A)
                bit = !bit;
            if (!bit)
                *cpu.P &= unchecked((byte)~FLAG_C);
            return 0;
        }

        public static int _ASM_OR1(SMP cpu, ref SPC700.ICacheEntry op)
        {
            ushort encoded = (ushort)(cpu.instructionBytes[1] | (cpu.instructionBytes[2] << 8));
            ushort address = (ushort)(encoded & 0x1FFF);
            byte mask = (byte)(1 << (encoded >> 13));
            int result = cpu.bus.Read_SMP(cpu, address, TMP, 8);
            if (result < 0)
                return result;

            bool bit = (cpu.GPr[TMP].u8 & mask) != 0;
            if (cpu.runState->Opcode == 0x2A)
                bit = !bit;
            if (bit)
                *cpu.P |= FLAG_C;
            return 0;
        }

        public static int _ASM_EOR1(SMP cpu, ref SPC700.ICacheEntry op)
        {
            ushort encoded = (ushort)(cpu.instructionBytes[1] | (cpu.instructionBytes[2] << 8));
            ushort address = (ushort)(encoded & 0x1FFF);
            byte mask = (byte)(1 << (encoded >> 13));
            int result = cpu.bus.Read_SMP(cpu, address, TMP, 8);
            if (result < 0)
                return result;
            if ((cpu.GPr[TMP].u8 & mask) != 0)
                *cpu.P ^= FLAG_C;
            return 0;
        }
        public static int _ASM_ASL(SMP cpu, ref SPC700.ICacheEntry op)
        {
            int target = TMP;
            ushort address = 0;
            byte first = cpu.instructionBytes[1];
            ushort basePage = (ushort)((*cpu.P & FLAG_P) != 0 ? 0x100 : 0);

            switch (cpu.runState->Opcode)
            {
                case 0x0B:
                    address = (ushort)(basePage | first);
                    break;
                case 0x0C:
                    address = (ushort)(first | (cpu.instructionBytes[2] << 8));
                    break;
                case 0x1B:
                    address = (ushort)(basePage | (byte)(first + cpu.GPr[X].u8));
                    break;
                case 0x1C:
                    target = A;
                    break;
                default:
                    return UnknownInstruction;
            }

            if (target == TMP)
            {
                int result = cpu.bus.Read_SMP(cpu, address, TMP, 8);
                if (result < 0)
                    return result;
            }

            int oldValue = cpu.GPr[target].u8;
            int oldCarry = (*cpu.P & FLAG_C) != 0 ? 1 : 0;
            int resultValue = oldValue << 1;
            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z | FLAG_C));
            if ((oldValue & 0x80) != 0)
                *cpu.P |= FLAG_C;
            cpu.GPr[target].u8 = (byte)resultValue;
            if (cpu.GPr[target].u8 == 0)
                *cpu.P |= FLAG_Z;
            if ((cpu.GPr[target].u8 & 0x80) != 0)
                *cpu.P |= FLAG_N;

            if (target == TMP)
                return cpu.bus.Write_SMP(cpu, address, TMP, 8);
            return 0;
        }

        public static int _ASM_LSR(SMP cpu, ref SPC700.ICacheEntry op)
        {
            int target = TMP;
            ushort address = 0;
            byte first = cpu.instructionBytes[1];
            ushort basePage = (ushort)((*cpu.P & FLAG_P) != 0 ? 0x100 : 0);

            switch (cpu.runState->Opcode)
            {
                case 0x4B:
                    address = (ushort)(basePage | first);
                    break;
                case 0x4C:
                    address = (ushort)(first | (cpu.instructionBytes[2] << 8));
                    break;
                case 0x5B:
                    address = (ushort)(basePage | (byte)(first + cpu.GPr[X].u8));
                    break;
                case 0x5C:
                    target = A;
                    break;
                default:
                    return UnknownInstruction;
            }

            if (target == TMP)
            {
                int result = cpu.bus.Read_SMP(cpu, address, TMP, 8);
                if (result < 0)
                    return result;
            }

            int oldValue = cpu.GPr[target].u8;
            int oldCarry = (*cpu.P & FLAG_C) != 0 ? 1 : 0;
            int resultValue = oldValue >> 1;
            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z | FLAG_C));
            if ((oldValue & 1) != 0)
                *cpu.P |= FLAG_C;
            cpu.GPr[target].u8 = (byte)resultValue;
            if (cpu.GPr[target].u8 == 0)
                *cpu.P |= FLAG_Z;
            if ((cpu.GPr[target].u8 & 0x80) != 0)
                *cpu.P |= FLAG_N;

            if (target == TMP)
                return cpu.bus.Write_SMP(cpu, address, TMP, 8);
            return 0;
        }

        public static int _ASM_ROL(SMP cpu, ref SPC700.ICacheEntry op)
        {
            int target = TMP;
            ushort address = 0;
            byte first = cpu.instructionBytes[1];
            ushort basePage = (ushort)((*cpu.P & FLAG_P) != 0 ? 0x100 : 0);

            switch (cpu.runState->Opcode)
            {
                case 0x2B:
                    address = (ushort)(basePage | first);
                    break;
                case 0x2C:
                    address = (ushort)(first | (cpu.instructionBytes[2] << 8));
                    break;
                case 0x3B:
                    address = (ushort)(basePage | (byte)(first + cpu.GPr[X].u8));
                    break;
                case 0x3C:
                    target = A;
                    break;
                default:
                    return UnknownInstruction;
            }

            if (target == TMP)
            {
                int result = cpu.bus.Read_SMP(cpu, address, TMP, 8);
                if (result < 0)
                    return result;
            }

            int oldValue = cpu.GPr[target].u8;
            int oldCarry = (*cpu.P & FLAG_C) != 0 ? 1 : 0;
            int resultValue = (oldValue << 1) | oldCarry;
            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z | FLAG_C));
            if ((oldValue & 0x80) != 0)
                *cpu.P |= FLAG_C;
            cpu.GPr[target].u8 = (byte)resultValue;
            if (cpu.GPr[target].u8 == 0)
                *cpu.P |= FLAG_Z;
            if ((cpu.GPr[target].u8 & 0x80) != 0)
                *cpu.P |= FLAG_N;

            if (target == TMP)
                return cpu.bus.Write_SMP(cpu, address, TMP, 8);
            return 0;
        }

        public static int _ASM_ROR(SMP cpu, ref SPC700.ICacheEntry op)
        {
            int target = TMP;
            ushort address = 0;
            byte first = cpu.instructionBytes[1];
            ushort basePage = (ushort)((*cpu.P & FLAG_P) != 0 ? 0x100 : 0);

            switch (cpu.runState->Opcode)
            {
                case 0x6B:
                    address = (ushort)(basePage | first);
                    break;
                case 0x6C:
                    address = (ushort)(first | (cpu.instructionBytes[2] << 8));
                    break;
                case 0x7B:
                    address = (ushort)(basePage | (byte)(first + cpu.GPr[X].u8));
                    break;
                case 0x7C:
                    target = A;
                    break;
                default:
                    return UnknownInstruction;
            }

            if (target == TMP)
            {
                int result = cpu.bus.Read_SMP(cpu, address, TMP, 8);
                if (result < 0)
                    return result;
            }

            int oldValue = cpu.GPr[target].u8;
            int oldCarry = (*cpu.P & FLAG_C) != 0 ? 1 : 0;
            int resultValue = (oldValue >> 1) | (oldCarry << 7);
            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z | FLAG_C));
            if ((oldValue & 1) != 0)
                *cpu.P |= FLAG_C;
            cpu.GPr[target].u8 = (byte)resultValue;
            if (cpu.GPr[target].u8 == 0)
                *cpu.P |= FLAG_Z;
            if ((cpu.GPr[target].u8 & 0x80) != 0)
                *cpu.P |= FLAG_N;

            if (target == TMP)
                return cpu.bus.Write_SMP(cpu, address, TMP, 8);
            return 0;
        }

    }
}

