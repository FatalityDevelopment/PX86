using PX86;

namespace PX86.SNESEmulator.SCPU
{
    public unsafe partial class SCPU
    {

        private const byte MODE_IMP = 0;
        private const byte MODE_IMM = 1;
        private const byte MODE_ACC = 2;
        private const byte MODE_STACK = 3;
        private const byte MODE_STACKY = 4;
        private const byte MODE_DP = 5;
        private const byte MODE_DPX = 6;
        private const byte MODE_DPY = 7;
        private const byte MODE_ABS = 8;
        private const byte MODE_ABSX = 9;
        private const byte MODE_ABSY = 10;
        private const byte MODE_LONG = 11;
        private const byte MODE_LONGX = 12;
        private const byte MODE_DPIX = 13;
        private const byte MODE_DPI = 14;
        private const byte MODE_DPIY = 15;
        private const byte MODE_DPIL = 16;
        private const byte MODE_DPILY = 17;
        private const byte MODE_REL = 18;
        private const byte MODE_REL16 = 19;
        private const byte MODE_ABSIND = 20;
        private const byte MODE_ABSINDX = 21;
        private const byte MODE_ABSINDL = 22;

        private static readonly byte[] OpcodeAddressModes =
        [
            MODE_IMP, MODE_DPIX, MODE_IMM, MODE_STACK, MODE_DP, MODE_DP, MODE_DP, MODE_DPIL, MODE_IMP, MODE_IMM, MODE_ACC, MODE_IMP, MODE_ABS, MODE_ABS, MODE_ABS, MODE_LONG,
            MODE_REL, MODE_DPIY, MODE_DPI, MODE_STACKY, MODE_DP, MODE_DPX, MODE_DPX, MODE_DPILY, MODE_IMP, MODE_ABSY, MODE_ACC, MODE_IMP, MODE_ABS, MODE_ABSX, MODE_ABSX, MODE_LONGX,
            MODE_ABS, MODE_DPIX, MODE_LONG, MODE_STACK, MODE_DP, MODE_DP, MODE_DP, MODE_DPIL, MODE_IMP, MODE_IMM, MODE_ACC, MODE_IMP, MODE_ABS, MODE_ABS, MODE_ABS, MODE_LONG,
            MODE_REL, MODE_DPIY, MODE_DPI, MODE_STACKY, MODE_DPX, MODE_DPX, MODE_DPX, MODE_DPILY, MODE_IMP, MODE_ABSY, MODE_ACC, MODE_IMP, MODE_ABSX, MODE_ABSX, MODE_ABSX, MODE_LONGX,
            MODE_IMP, MODE_DPIX, MODE_IMM, MODE_STACK, MODE_DP, MODE_DP, MODE_DP, MODE_DPIL, MODE_IMP, MODE_IMM, MODE_ACC, MODE_IMP, MODE_ABS, MODE_ABS, MODE_ABS, MODE_LONG,
            MODE_REL, MODE_DPIY, MODE_DPI, MODE_STACKY, MODE_DP, MODE_DPX, MODE_DPX, MODE_DPILY, MODE_IMP, MODE_ABSY, MODE_ACC, MODE_IMP, MODE_LONG, MODE_ABSX, MODE_ABSX, MODE_LONGX,
            MODE_IMP, MODE_DPIX, MODE_REL16, MODE_STACK, MODE_DP, MODE_DP, MODE_DP, MODE_DPIL, MODE_IMP, MODE_IMM, MODE_ACC, MODE_IMP, MODE_ABSIND, MODE_ABS, MODE_ABS, MODE_LONG,
            MODE_REL, MODE_DPIY, MODE_DPI, MODE_STACKY, MODE_DPX, MODE_DPX, MODE_DPX, MODE_DPILY, MODE_IMP, MODE_ABSY, MODE_IMP, MODE_IMP, MODE_ABSINDX, MODE_ABSX, MODE_ABSX, MODE_LONGX,
            MODE_REL, MODE_DPIX, MODE_REL16, MODE_STACK, MODE_DP, MODE_DP, MODE_DP, MODE_DPIL, MODE_IMP, MODE_IMM, MODE_IMP, MODE_IMP, MODE_ABS, MODE_ABS, MODE_ABS, MODE_LONG,
            MODE_REL, MODE_DPIY, MODE_DPI, MODE_STACKY, MODE_DPX, MODE_DPX, MODE_DPY, MODE_DPILY, MODE_IMP, MODE_ABSY, MODE_IMP, MODE_IMP, MODE_ABS, MODE_ABSX, MODE_ABSX, MODE_LONGX,
            MODE_IMM, MODE_DPIX, MODE_IMM, MODE_STACK, MODE_DP, MODE_DP, MODE_DP, MODE_DPIL, MODE_IMP, MODE_IMM, MODE_IMP, MODE_IMP, MODE_ABS, MODE_ABS, MODE_ABS, MODE_LONG,
            MODE_REL, MODE_DPIY, MODE_DPI, MODE_STACKY, MODE_DPX, MODE_DPX, MODE_DPY, MODE_DPILY, MODE_IMP, MODE_ABSY, MODE_IMP, MODE_IMP, MODE_ABSX, MODE_ABSX, MODE_ABSY, MODE_LONGX,
            MODE_IMM, MODE_DPIX, MODE_IMM, MODE_STACK, MODE_DP, MODE_DP, MODE_DP, MODE_DPIL, MODE_IMP, MODE_IMM, MODE_IMP, MODE_IMP, MODE_ABS, MODE_ABS, MODE_ABS, MODE_LONG,
            MODE_REL, MODE_DPIY, MODE_DPI, MODE_STACKY, MODE_DP, MODE_DPX, MODE_DPX, MODE_DPILY, MODE_IMP, MODE_ABSY, MODE_IMP, MODE_IMP, MODE_ABSINDL, MODE_ABSX, MODE_ABSX, MODE_LONGX,
            MODE_IMM, MODE_DPIX, MODE_IMM, MODE_STACK, MODE_DP, MODE_DP, MODE_DP, MODE_DPIL, MODE_IMP, MODE_IMM, MODE_IMP, MODE_IMP, MODE_ABS, MODE_ABS, MODE_ABS, MODE_LONG,
            MODE_REL, MODE_DPIY, MODE_DPI, MODE_STACKY, MODE_DP, MODE_DPX, MODE_DPX, MODE_DPILY, MODE_IMP, MODE_ABSY, MODE_IMP, MODE_IMP, MODE_ABSINDX, MODE_ABSX, MODE_ABSX, MODE_LONGX
        ];

        private static void SetNZ(SCPU cpu, uint value, int bits)
        {
            uint mask = bits == 8 ? 0xFFu : 0xFFFFu;
            uint sign = bits == 8 ? 0x80u : 0x8000u;
            value &= mask;

            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z));
            if (value == 0)
                *cpu.P |= FLAG_Z;
            if ((value & sign) != 0)
                *cpu.P |= FLAG_N;
        }

        private static uint DecimalArithmetic(SCPU cpu, uint left, uint right, uint carry, int bits, bool subtract)
        {
            int operand = (int)(subtract ? right ^ (bits == 8 ? 0xFFu : 0xFFFFu) : right);
            int result = 0;
            bool overflow = false;
            for (int shift = 0; shift < bits; shift += 4)
            {
                int lowerMask = (1 << shift) - 1;
                int digitMask = 15 << shift;
                result = ((int)left & digitMask) + (operand & digitMask)
                    + ((int)carry << shift) + (result & lowerMask);
                // V observes the final binary digit before its decimal correction.
                if (shift == bits - 4)
                    overflow = (~((int)left ^ operand) & ((int)left ^ result) & (1 << (bits - 1))) != 0;
                int limit = (16 << shift) - 1;
                if (subtract ? result <= limit : result > ((9 << shift) | lowerMask))
                    result += (subtract ? -6 : 6) << shift;
                carry = result > limit ? 1u : 0u;
            }
            *cpu.P = (byte)((*cpu.P & ~(FLAG_C | FLAG_V)) | (carry != 0 ? FLAG_C : 0) | (overflow ? FLAG_V : 0));
            return (uint)result & (bits == 8 ? 0xFFu : 0xFFFFu);
        }

        private static ushort DirectAddress(SCPU cpu, int offset)
        {
            ushort direct = cpu.GPr[D].u16;
            return cpu.runState->Emulation && (direct & 255) == 0
                ? (ushort)(direct | (byte)offset) : (ushort)(direct + offset);
        }

        private static int ReadPointer(SCPU cpu, uint address, int bits, bool wrapPage)
        {
            uint value = 0;
            for (int part = 0; part < bits / 8; part++)
            {
                uint next = wrapPage ? (address & 0xFF00) | (byte)(address + part)
                    : (address & 0xFF0000) | (uint)(ushort)(address + part);
                int result = cpu.bus.Read_SCPU(cpu, next, TMP, 8);
                if (result < 0) return result;
                value |= (uint)cpu.GPr[TMP].u8 << (part * 8);
            }
            cpu.GPr[TMP].u32 = value;
            return 0;
        }

        private static int Address(SCPU cpu, ref W65C816.ICacheEntry op, out uint address)
        {
            uint operand = op.Reg0;
            uint pointer;
            int result;
            address = 0;

            byte mode = OpcodeAddressModes[cpu.runState->Opcode];
            if (mode is MODE_DP or MODE_DPX or MODE_DPY or MODE_DPIX or MODE_DPI or MODE_DPIY or MODE_DPIL or MODE_DPILY)
                if (cpu.GPr[D].u8 != 0) cpu.runState->Count += 6;
            if (mode is MODE_DPX or MODE_DPY or MODE_DPIX or MODE_STACK)
                cpu.runState->Count += 6;
            if (mode == MODE_STACKY)
                cpu.runState->Count += 12;

            switch (OpcodeAddressModes[cpu.runState->Opcode])
            {
                case MODE_DP:
                    address = (ushort)(cpu.GPr[D].u16 + (byte)operand);
                    return 0;

                case MODE_DPX:
                    address = DirectAddress(cpu, (byte)operand + cpu.GPr[X].u16);
                    return 0;

                case MODE_DPY:
                    address = DirectAddress(cpu, (byte)operand + cpu.GPr[Y].u16);
                    return 0;

                case MODE_ABS:
                    address = ((uint)*cpu.DBR << 16) | (ushort)operand;
                    return 0;

                case MODE_ABSX:
                    IndexedCycle(cpu, (ushort)operand, cpu.GPr[X].u16);
                    address = (((uint)*cpu.DBR << 16) + (ushort)operand + cpu.GPr[X].u16) & 0xFFFFFF;
                    return 0;

                case MODE_ABSY:
                    IndexedCycle(cpu, (ushort)operand, cpu.GPr[Y].u16);
                    address = (((uint)*cpu.DBR << 16) + (ushort)operand + cpu.GPr[Y].u16) & 0xFFFFFF;
                    return 0;

                case MODE_LONG:
                    address = operand & 0xFFFFFF;
                    return 0;

                case MODE_LONGX:
                    address = (operand + cpu.GPr[X].u16) & 0xFFFFFF;
                    return 0;

                case MODE_DPIX:
                    pointer = DirectAddress(cpu, (byte)operand + cpu.GPr[X].u16);
                    result = ReadPointer(cpu, pointer, 16, cpu.runState->Emulation && cpu.GPr[D].u8 == 0);
                    if (result < 0)
                        return result;
                    address = ((uint)*cpu.DBR << 16) | cpu.GPr[TMP].u16;
                    return 0;

                case MODE_DPI:
                    pointer = (ushort)(cpu.GPr[D].u16 + (byte)operand);
                    result = ReadPointer(cpu, pointer, 16, cpu.runState->Emulation && (cpu.GPr[D].u16 & 255) == 0);
                    if (result < 0)
                        return result;
                    address = ((uint)*cpu.DBR << 16) | cpu.GPr[TMP].u16;
                    return 0;

                case MODE_DPIY:
                    pointer = (ushort)(cpu.GPr[D].u16 + (byte)operand);
                    result = ReadPointer(cpu, pointer, 16, cpu.runState->Emulation && (cpu.GPr[D].u16 & 255) == 0);
                    if (result < 0)
                        return result;
                    IndexedCycle(cpu, cpu.GPr[TMP].u16, cpu.GPr[Y].u16);
                    address = (((uint)*cpu.DBR << 16) + cpu.GPr[TMP].u16 + cpu.GPr[Y].u16) & 0xFFFFFF;
                    return 0;

                case MODE_DPIL:
                    pointer = (ushort)(cpu.GPr[D].u16 + (byte)operand);
                    result = ReadPointer(cpu, pointer, 24, false);
                    if (result < 0)
                        return result;
                    address = cpu.GPr[TMP].u32 & 0xFFFFFF;
                    return 0;

                case MODE_DPILY:
                    pointer = (ushort)(cpu.GPr[D].u16 + (byte)operand);
                    result = ReadPointer(cpu, pointer, 24, false);
                    if (result < 0)
                        return result;
                    address = (cpu.GPr[TMP].u32 + cpu.GPr[Y].u16) & 0xFFFFFF;
                    return 0;

                case MODE_STACK:
                    address = (ushort)(cpu.GPr[S].u16 + (byte)operand);
                    return 0;

                case MODE_STACKY:
                    pointer = (ushort)(cpu.GPr[S].u16 + (byte)operand);
                    result = ReadPointer(cpu, pointer, 16, false);
                    if (result < 0)
                        return result;
                    address = (((uint)*cpu.DBR << 16) + cpu.GPr[TMP].u16 + cpu.GPr[Y].u16) & 0xFFFFFF;
                    return 0;

                default:
                    return UnknownInstruction;
            }
        }

        private static void IndexedCycle(SCPU cpu, ushort address, ushort index)
        {
            byte opcode = cpu.runState->Opcode;
            bool write = opcode is 0x91 or 0x99 or 0x9D or 0x9E
                or 0x1E or 0x3E or 0x5E or 0x7E or 0xDE or 0xFE;
            if (write || (*cpu.P & FLAG_X) == 0 || (address & 255) + index > 255)
                cpu.runState->Count += 6;
        }

        private static bool WrapDataBank(SCPU cpu, uint address, int bits)
        {
            return bits == 16 && address == 0xFFFF &&
                OpcodeAddressModes[cpu.runState->Opcode] is MODE_DP or MODE_DPX or MODE_DPY or MODE_STACK;
        }

        private static int ReadData(SCPU cpu, uint address, int register, int bits)
        {
            if (!WrapDataBank(cpu, address, bits))
                return cpu.bus.Read_SCPU(cpu, address, register, bits);
            int result = cpu.bus.Read_SCPU(cpu, address, register, 8);
            if (result < 0) return result;
            byte low = cpu.GPr[register].u8;
            result = cpu.bus.Read_SCPU(cpu, 0, register, 8);
            if (result == 0)
                cpu.GPr[register].u16 = (ushort)(low | cpu.GPr[register].u8 << 8);
            return result;
        }

        private static int WriteData(SCPU cpu, uint address, int register, int bits)
        {
            if (!WrapDataBank(cpu, address, bits))
                return cpu.bus.Write_SCPU(cpu, address, register, bits);
            ushort value = cpu.GPr[register].u16;
            int result = cpu.bus.Write_SCPU(cpu, address, register, 8);
            if (result < 0) return result;
            cpu.GPr[DMA].u8 = (byte)(value >> 8);
            return cpu.bus.Write_SCPU(cpu, 0, DMA, 8);
        }

        private static int Push(SCPU cpu, uint value, int bits, bool native = false)
        {
            int result;
            if (bits == 16)
            {
                cpu.GPr[DMA].u8 = (byte)(value >> 8);
                result = cpu.bus.Write_SCPU(cpu, cpu.GPr[S].u16, DMA, 8);
                if (result < 0)
                    return result;
                cpu.GPr[S].u16 = (ushort)(cpu.GPr[S].u16 - 1);
                if (cpu.runState->Emulation && !native)
                    cpu.GPr[S].u8H = 1;
            }

            cpu.GPr[DMA].u8 = (byte)value;
            result = cpu.bus.Write_SCPU(cpu, cpu.GPr[S].u16, DMA, 8);
            if (result < 0)
                return result;
            cpu.GPr[S].u16 = (ushort)(cpu.GPr[S].u16 - 1);

            if (cpu.runState->Emulation && !native)
                cpu.GPr[S].u8H = 1;
            return 0;
        }

        private static int Pull(SCPU cpu, int bits, bool native = false)
        {
            cpu.GPr[S].u16 = (ushort)(cpu.GPr[S].u16 + 1);
            if (cpu.runState->Emulation && !native)
                cpu.GPr[S].u8H = 1;

            int result = cpu.bus.Read_SCPU(cpu, cpu.GPr[S].u16, DATA, 8);
            if (result < 0)
                return result;
            ushort value = cpu.GPr[DATA].u8;

            if (bits == 16)
            {
                cpu.GPr[S].u16 = (ushort)(cpu.GPr[S].u16 + 1);
                if (cpu.runState->Emulation && !native)
                    cpu.GPr[S].u8H = 1;
                result = cpu.bus.Read_SCPU(cpu, cpu.GPr[S].u16, DATA, 8);
                if (result < 0)
                    return result;
                value |= (ushort)(cpu.GPr[DATA].u8 << 8);
            }

            cpu.GPr[DATA].u16 = value;
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- ADC
        public static int _ASM_ADC(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_M) != 0 ? 8 : 16;
            uint value;
            int status;

            if (OpcodeAddressModes[cpu.runState->Opcode] == MODE_IMM)
            {
                value = op.Reg0;
            }
            else
            {
                status = Address(cpu, ref op, out uint address);
                if (status < 0)
                    return status;
                status = ReadData(cpu, address, DATA, bits);
                if (status < 0)
                    return status;
                value = bits == 8 ? cpu.GPr[DATA].u8 : cpu.GPr[DATA].u16;
            }

            uint mask = bits == 8 ? 0xFFu : 0xFFFFu;
            uint sign = bits == 8 ? 0x80u : 0x8000u;
            value &= mask;
            uint left = bits == 8 ? cpu.GPr[A].u8 : cpu.GPr[A].u16;
            uint carry = (uint)(*cpu.P & FLAG_C);
            uint operand = value;
            uint sum = left + operand + carry;
            uint result = sum & mask;

            *cpu.P &= unchecked((byte)~(FLAG_C | FLAG_V));
            if (sum > mask)
                *cpu.P |= FLAG_C;
            if (((~(left ^ operand) & (left ^ result)) & sign) != 0)
                *cpu.P |= FLAG_V;

            if ((*cpu.P & FLAG_D) != 0)
                result = DecimalArithmetic(cpu, left, value, carry, bits, false);

            if (bits == 8)
                cpu.GPr[A].u8 = (byte)result;
            else
                cpu.GPr[A].u16 = (ushort)result;
            SetNZ(cpu, result, bits);
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- AND
        public static int _ASM_AND(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_M) != 0 ? 8 : 16;
            uint value;
            int status;

            if (OpcodeAddressModes[cpu.runState->Opcode] == MODE_IMM)
            {
                value = op.Reg0;
            }
            else
            {
                status = Address(cpu, ref op, out uint address);
                if (status < 0)
                    return status;
                status = ReadData(cpu, address, DATA, bits);
                if (status < 0)
                    return status;
                value = bits == 8 ? cpu.GPr[DATA].u8 : cpu.GPr[DATA].u16;
            }

            uint mask = bits == 8 ? 0xFFu : 0xFFFFu;
            uint sign = bits == 8 ? 0x80u : 0x8000u;
            value &= mask;
            uint acc = bits == 8 ? cpu.GPr[A].u8 : cpu.GPr[A].u16;
            uint result = (acc & value) & mask;
            if (bits == 8)
                cpu.GPr[A].u8 = (byte)result;
            else
                cpu.GPr[A].u16 = (ushort)result;
            SetNZ(cpu, result, bits);
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- ASL
        public static int _ASM_ASL(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_M) != 0 ? 8 : 16;
            uint mask = bits == 8 ? 0xFFu : 0xFFFFu;
            uint sign = bits == 8 ? 0x80u : 0x8000u;
            bool accumulator = OpcodeAddressModes[cpu.runState->Opcode] == MODE_ACC;
            uint value;
            uint address = 0;
            int status;

            if (accumulator)
            {
                value = bits == 8 ? cpu.GPr[A].u8 : cpu.GPr[A].u16;
            }
            else
            {
                status = Address(cpu, ref op, out address);
                if (status < 0)
                    return status;
                status = ReadData(cpu, address, DATA, bits);
                if (status < 0)
                    return status;
                value = bits == 8 ? cpu.GPr[DATA].u8 : cpu.GPr[DATA].u16;
            }
            uint result = (value << 1) & mask;
            *cpu.P &= unchecked((byte)~FLAG_C);
            if ((value & sign) != 0)
                *cpu.P |= FLAG_C;
            SetNZ(cpu, result, bits);

            if (accumulator)
            {
                if (bits == 8)
                    cpu.GPr[A].u8 = (byte)result;
                else
                    cpu.GPr[A].u16 = (ushort)result;
                return 0;
            }

            cpu.GPr[DATA].u16 = (ushort)result;
            return WriteData(cpu, address, DATA, bits);
        }

        //---------------------------------------------------------------------------------------------------------- BCC
        public static int _ASM_BCC(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            if ((*cpu.P & FLAG_C) == 0)
                cpu.GPr[PC].u16 = (ushort)(cpu.GPr[PC].u16 + (sbyte)op.Reg0);

            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- BCS
        public static int _ASM_BCS(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            if ((*cpu.P & FLAG_C) != 0)
                cpu.GPr[PC].u16 = (ushort)(cpu.GPr[PC].u16 + (sbyte)op.Reg0);

            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- BEQ
        public static int _ASM_BEQ(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            if ((*cpu.P & FLAG_Z) != 0)
                cpu.GPr[PC].u16 = (ushort)(cpu.GPr[PC].u16 + (sbyte)op.Reg0);

            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- BIT
        public static int _ASM_BIT(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_M) != 0 ? 8 : 16;
            uint value;
            int status;

            if (OpcodeAddressModes[cpu.runState->Opcode] == MODE_IMM)
            {
                value = op.Reg0;
            }
            else
            {
                status = Address(cpu, ref op, out uint address);
                if (status < 0)
                    return status;
                status = ReadData(cpu, address, DATA, bits);
                if (status < 0)
                    return status;
                value = bits == 8 ? cpu.GPr[DATA].u8 : cpu.GPr[DATA].u16;
            }

            uint mask = bits == 8 ? 0xFFu : 0xFFFFu;
            uint sign = bits == 8 ? 0x80u : 0x8000u;
            value &= mask;
            uint acc = bits == 8 ? cpu.GPr[A].u8 : cpu.GPr[A].u16;
            *cpu.P &= unchecked((byte)~FLAG_Z);
            if ((acc & value) == 0)
                *cpu.P |= FLAG_Z;

            if (OpcodeAddressModes[cpu.runState->Opcode] != MODE_IMM)
            {
                *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_V));
                if ((value & sign) != 0)
                    *cpu.P |= FLAG_N;
                if ((value & (sign >> 1)) != 0)
                    *cpu.P |= FLAG_V;
            }
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- BMI
        public static int _ASM_BMI(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            if ((*cpu.P & FLAG_N) != 0)
                cpu.GPr[PC].u16 = (ushort)(cpu.GPr[PC].u16 + (sbyte)op.Reg0);

            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- BNE
        public static int _ASM_BNE(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            if ((*cpu.P & FLAG_Z) == 0)
                cpu.GPr[PC].u16 = (ushort)(cpu.GPr[PC].u16 + (sbyte)op.Reg0);

            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- BPL
        public static int _ASM_BPL(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            if ((*cpu.P & FLAG_N) == 0)
                cpu.GPr[PC].u16 = (ushort)(cpu.GPr[PC].u16 + (sbyte)op.Reg0);

            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- BRA
        public static int _ASM_BRA(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            cpu.GPr[PC].u16 = (ushort)(cpu.GPr[PC].u16 + (sbyte)op.Reg0);
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- BRK
        public static int _ASM_BRK(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int status;
            if (!cpu.runState->Emulation)
            {
                status = Push(cpu, *cpu.PBR, 8);
                if (status < 0)
                    return status;
            }

            status = Push(cpu, cpu.GPr[PC].u16, 16);
            if (status < 0)
                return status;
            status = Push(cpu, (byte)(*cpu.P | (cpu.runState->Emulation ? 0x10 : 0)), 8);
            if (status < 0)
                return status;

            *cpu.P |= FLAG_I;
            *cpu.P &= unchecked((byte)~FLAG_D);
            *cpu.PBR = 0;
            status = cpu.bus.Read_SCPU(cpu, (cpu.runState->Emulation ? 0xFFFEu : 0xFFE6u), TMP, 16);
            if (status < 0)
                return status;
            cpu.GPr[PC].u16 = cpu.GPr[TMP].u16;
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- BRL
        public static int _ASM_BRL(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            cpu.GPr[PC].u16 = (ushort)(cpu.GPr[PC].u16 + (short)op.Reg0);
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- BVC
        public static int _ASM_BVC(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            if ((*cpu.P & FLAG_V) == 0)
                cpu.GPr[PC].u16 = (ushort)(cpu.GPr[PC].u16 + (sbyte)op.Reg0);

            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- BVS
        public static int _ASM_BVS(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            if ((*cpu.P & FLAG_V) != 0)
                cpu.GPr[PC].u16 = (ushort)(cpu.GPr[PC].u16 + (sbyte)op.Reg0);

            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- CLC
        public static int _ASM_CLC(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            *cpu.P &= unchecked((byte)~FLAG_C);
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- CLD
        public static int _ASM_CLD(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            *cpu.P &= unchecked((byte)~FLAG_D);
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- CLI
        public static int _ASM_CLI(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            *cpu.P &= unchecked((byte)~FLAG_I);
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- CLV
        public static int _ASM_CLV(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            *cpu.P &= unchecked((byte)~FLAG_V);
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- CMP
        public static int _ASM_CMP(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_M) != 0 ? 8 : 16;
            uint value;
            int status;

            if (OpcodeAddressModes[cpu.runState->Opcode] == MODE_IMM)
            {
                value = op.Reg0;
            }
            else
            {
                status = Address(cpu, ref op, out uint address);
                if (status < 0)
                    return status;
                status = ReadData(cpu, address, DATA, bits);
                if (status < 0)
                    return status;
                value = bits == 8 ? cpu.GPr[DATA].u8 : cpu.GPr[DATA].u16;
            }

            uint mask = bits == 8 ? 0xFFu : 0xFFFFu;
            uint sign = bits == 8 ? 0x80u : 0x8000u;
            value &= mask;
            uint left = (bits == 8 ? cpu.GPr[A].u8 : cpu.GPr[A].u16);
            uint result = (left - value) & mask;
            *cpu.P &= unchecked((byte)~FLAG_C);
            if (left >= value)
                *cpu.P |= FLAG_C;
            SetNZ(cpu, result, bits);
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- COP
        public static int _ASM_COP(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int status;
            if (!cpu.runState->Emulation)
            {
                status = Push(cpu, *cpu.PBR, 8);
                if (status < 0)
                    return status;
            }

            status = Push(cpu, cpu.GPr[PC].u16, 16);
            if (status < 0)
                return status;
            status = Push(cpu, (byte)(*cpu.P | (cpu.runState->Emulation ? 0x10 : 0)), 8);
            if (status < 0)
                return status;

            *cpu.P |= FLAG_I;
            *cpu.P &= unchecked((byte)~FLAG_D);
            *cpu.PBR = 0;
            status = cpu.bus.Read_SCPU(cpu, (cpu.runState->Emulation ? 0xFFF4u : 0xFFE4u), TMP, 16);
            if (status < 0)
                return status;
            cpu.GPr[PC].u16 = cpu.GPr[TMP].u16;
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- CPX
        public static int _ASM_CPX(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_X) != 0 ? 8 : 16;
            uint value;
            int status;

            if (OpcodeAddressModes[cpu.runState->Opcode] == MODE_IMM)
            {
                value = op.Reg0;
            }
            else
            {
                status = Address(cpu, ref op, out uint address);
                if (status < 0)
                    return status;
                status = ReadData(cpu, address, DATA, bits);
                if (status < 0)
                    return status;
                value = bits == 8 ? cpu.GPr[DATA].u8 : cpu.GPr[DATA].u16;
            }

            uint mask = bits == 8 ? 0xFFu : 0xFFFFu;
            uint sign = bits == 8 ? 0x80u : 0x8000u;
            value &= mask;
            uint left = (bits == 8 ? cpu.GPr[X].u8 : cpu.GPr[X].u16);
            uint result = (left - value) & mask;
            *cpu.P &= unchecked((byte)~FLAG_C);
            if (left >= value)
                *cpu.P |= FLAG_C;
            SetNZ(cpu, result, bits);
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- CPY
        public static int _ASM_CPY(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_X) != 0 ? 8 : 16;
            uint value;
            int status;

            if (OpcodeAddressModes[cpu.runState->Opcode] == MODE_IMM)
            {
                value = op.Reg0;
            }
            else
            {
                status = Address(cpu, ref op, out uint address);
                if (status < 0)
                    return status;
                status = ReadData(cpu, address, DATA, bits);
                if (status < 0)
                    return status;
                value = bits == 8 ? cpu.GPr[DATA].u8 : cpu.GPr[DATA].u16;
            }

            uint mask = bits == 8 ? 0xFFu : 0xFFFFu;
            uint sign = bits == 8 ? 0x80u : 0x8000u;
            value &= mask;
            uint left = (bits == 8 ? cpu.GPr[Y].u8 : cpu.GPr[Y].u16);
            uint result = (left - value) & mask;
            *cpu.P &= unchecked((byte)~FLAG_C);
            if (left >= value)
                *cpu.P |= FLAG_C;
            SetNZ(cpu, result, bits);
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- DEC
        public static int _ASM_DEC(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_M) != 0 ? 8 : 16;
            uint mask = bits == 8 ? 0xFFu : 0xFFFFu;
            uint sign = bits == 8 ? 0x80u : 0x8000u;
            bool accumulator = OpcodeAddressModes[cpu.runState->Opcode] == MODE_ACC;
            uint value;
            uint address = 0;
            int status;

            if (accumulator)
            {
                value = bits == 8 ? cpu.GPr[A].u8 : cpu.GPr[A].u16;
            }
            else
            {
                status = Address(cpu, ref op, out address);
                if (status < 0)
                    return status;
                status = ReadData(cpu, address, DATA, bits);
                if (status < 0)
                    return status;
                value = bits == 8 ? cpu.GPr[DATA].u8 : cpu.GPr[DATA].u16;
            }
            uint result = (value - 1) & mask;
            SetNZ(cpu, result, bits);

            if (accumulator)
            {
                if (bits == 8)
                    cpu.GPr[A].u8 = (byte)result;
                else
                    cpu.GPr[A].u16 = (ushort)result;
                return 0;
            }

            cpu.GPr[DATA].u16 = (ushort)result;
            return WriteData(cpu, address, DATA, bits);
        }

        //---------------------------------------------------------------------------------------------------------- DEX
        public static int _ASM_DEX(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_X) != 0 ? 8 : 16;
            ushort value = (ushort)(cpu.GPr[X].u16 - 1);

            if (bits == 8)
                value &= 0xFF;

            cpu.GPr[X].u16 = value;
            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z));

            if (value == 0)
                *cpu.P |= FLAG_Z;
            if ((value & (bits == 8 ? 0x80 : 0x8000)) != 0)
                *cpu.P |= FLAG_N;

            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- DEY
        public static int _ASM_DEY(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_X) != 0 ? 8 : 16;
            ushort value = (ushort)(cpu.GPr[Y].u16 - 1);

            if (bits == 8)
                value &= 0xFF;

            cpu.GPr[Y].u16 = value;
            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z));

            if (value == 0)
                *cpu.P |= FLAG_Z;
            if ((value & (bits == 8 ? 0x80 : 0x8000)) != 0)
                *cpu.P |= FLAG_N;

            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- EOR
        public static int _ASM_EOR(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_M) != 0 ? 8 : 16;
            uint value;
            int status;

            if (OpcodeAddressModes[cpu.runState->Opcode] == MODE_IMM)
            {
                value = op.Reg0;
            }
            else
            {
                status = Address(cpu, ref op, out uint address);
                if (status < 0)
                    return status;
                status = ReadData(cpu, address, DATA, bits);
                if (status < 0)
                    return status;
                value = bits == 8 ? cpu.GPr[DATA].u8 : cpu.GPr[DATA].u16;
            }

            uint mask = bits == 8 ? 0xFFu : 0xFFFFu;
            uint sign = bits == 8 ? 0x80u : 0x8000u;
            value &= mask;
            uint acc = bits == 8 ? cpu.GPr[A].u8 : cpu.GPr[A].u16;
            uint result = (acc ^ value) & mask;
            if (bits == 8)
                cpu.GPr[A].u8 = (byte)result;
            else
                cpu.GPr[A].u16 = (ushort)result;
            SetNZ(cpu, result, bits);
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- INC
        public static int _ASM_INC(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_M) != 0 ? 8 : 16;
            uint mask = bits == 8 ? 0xFFu : 0xFFFFu;
            uint sign = bits == 8 ? 0x80u : 0x8000u;
            bool accumulator = OpcodeAddressModes[cpu.runState->Opcode] == MODE_ACC;
            uint value;
            uint address = 0;
            int status;

            if (accumulator)
            {
                value = bits == 8 ? cpu.GPr[A].u8 : cpu.GPr[A].u16;
            }
            else
            {
                status = Address(cpu, ref op, out address);
                if (status < 0)
                    return status;
                status = ReadData(cpu, address, DATA, bits);
                if (status < 0)
                    return status;
                value = bits == 8 ? cpu.GPr[DATA].u8 : cpu.GPr[DATA].u16;
            }
            uint result = (value + 1) & mask;
            SetNZ(cpu, result, bits);

            if (accumulator)
            {
                if (bits == 8)
                    cpu.GPr[A].u8 = (byte)result;
                else
                    cpu.GPr[A].u16 = (ushort)result;
                return 0;
            }

            cpu.GPr[DATA].u16 = (ushort)result;
            return WriteData(cpu, address, DATA, bits);
        }

        //---------------------------------------------------------------------------------------------------------- INX
        public static int _ASM_INX(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_X) != 0 ? 8 : 16;
            ushort value = (ushort)(cpu.GPr[X].u16 + 1);

            if (bits == 8)
                value &= 0xFF;

            cpu.GPr[X].u16 = value;
            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z));

            if (value == 0)
                *cpu.P |= FLAG_Z;
            if ((value & (bits == 8 ? 0x80 : 0x8000)) != 0)
                *cpu.P |= FLAG_N;

            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- INY
        public static int _ASM_INY(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_X) != 0 ? 8 : 16;
            ushort value = (ushort)(cpu.GPr[Y].u16 + 1);

            if (bits == 8)
                value &= 0xFF;

            cpu.GPr[Y].u16 = value;
            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z));

            if (value == 0)
                *cpu.P |= FLAG_Z;
            if ((value & (bits == 8 ? 0x80 : 0x8000)) != 0)
                *cpu.P |= FLAG_N;

            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- JML
        public static int _ASM_JML(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            if (cpu.runState->Opcode == 0x5C)
            {
                cpu.GPr[PC].u16 = (ushort)op.Reg0;
                *cpu.PBR = (byte)(op.Reg0 >> 16);
                return 0;
            }

            if (cpu.runState->Opcode == 0xDC)
            {
                int status = ReadPointer(cpu, (ushort)op.Reg0, 24, false);
                if (status < 0)
                    return status;
                uint address = cpu.GPr[TMP].u32 & 0xFFFFFF;
                cpu.GPr[PC].u16 = (ushort)address;
                *cpu.PBR = (byte)(address >> 16);
                return 0;
            }
            return UnknownInstruction;
        }

        //---------------------------------------------------------------------------------------------------------- JMP
        public static int _ASM_JMP(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            ushort target;
            int status;

            switch (cpu.runState->Opcode)
            {
                case 0x4C:
                    target = (ushort)op.Reg0;
                    break;

                case 0x6C:
                    status = ReadPointer(cpu, (ushort)op.Reg0, 16, false);
                    if (status < 0)
                        return status;
                    target = cpu.GPr[TMP].u16;
                    break;

                case 0x7C:
                    status = ReadPointer(cpu, ((uint)*cpu.PBR << 16) | (ushort)(op.Reg0 + cpu.GPr[X].u16), 16, false);
                    if (status < 0)
                        return status;
                    target = cpu.GPr[TMP].u16;
                    break;

                default:
                    return UnknownInstruction;
            }

            cpu.GPr[PC].u16 = target;
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- JSL
        public static int _ASM_JSL(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int result = Push(cpu, *cpu.PBR, 8, true);
            if (result < 0)
                return result;
            result = Push(cpu, (ushort)(cpu.GPr[PC].u16 - 1), 16, true);
            if (result < 0)
                return result;
            cpu.GPr[PC].u16 = (ushort)op.Reg0;
            *cpu.PBR = (byte)(op.Reg0 >> 16);
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- JSR
        public static int _ASM_JSR(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            ushort target;
            if (cpu.runState->Opcode == 0xFC)
            {
                uint pointer = (ushort)(op.Reg0 + cpu.GPr[X].u16);
                int status = ReadPointer(cpu, ((uint)*cpu.PBR << 16) | pointer, 16, false);
                if (status < 0)
                    return status;
                target = cpu.GPr[TMP].u16;
            }
            else
            {
                target = (ushort)op.Reg0;
            }

            int result = Push(cpu, (ushort)(cpu.GPr[PC].u16 - 1), 16, cpu.runState->Opcode == 0xFC);
            if (result < 0)
                return result;
            cpu.GPr[PC].u16 = target;
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- LDA
        public static int _ASM_LDA(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_M) != 0 ? 8 : 16;
            uint value;
            int status;

            if (OpcodeAddressModes[cpu.runState->Opcode] == MODE_IMM)
            {
                value = op.Reg0;
            }
            else
            {
                status = Address(cpu, ref op, out uint address);
                if (status < 0)
                    return status;
                status = ReadData(cpu, address, DATA, bits);
                if (status < 0)
                    return status;
                value = bits == 8 ? cpu.GPr[DATA].u8 : cpu.GPr[DATA].u16;
            }

            uint mask = bits == 8 ? 0xFFu : 0xFFFFu;
            uint sign = bits == 8 ? 0x80u : 0x8000u;
            value &= mask;
            if (bits == 8)
                cpu.GPr[A].u8 = (byte)value;
            else
                cpu.GPr[A].u16 = (ushort)value;
            SetNZ(cpu, value, bits);
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- LDX
        public static int _ASM_LDX(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_X) != 0 ? 8 : 16;
            uint value;
            int status;

            if (OpcodeAddressModes[cpu.runState->Opcode] == MODE_IMM)
            {
                value = op.Reg0;
            }
            else
            {
                status = Address(cpu, ref op, out uint address);
                if (status < 0)
                    return status;
                status = ReadData(cpu, address, DATA, bits);
                if (status < 0)
                    return status;
                value = bits == 8 ? cpu.GPr[DATA].u8 : cpu.GPr[DATA].u16;
            }

            uint mask = bits == 8 ? 0xFFu : 0xFFFFu;
            uint sign = bits == 8 ? 0x80u : 0x8000u;
            value &= mask;
            cpu.GPr[X].u16 = (ushort)value;
            SetNZ(cpu, value, bits);
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- LDY
        public static int _ASM_LDY(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_X) != 0 ? 8 : 16;
            uint value;
            int status;

            if (OpcodeAddressModes[cpu.runState->Opcode] == MODE_IMM)
            {
                value = op.Reg0;
            }
            else
            {
                status = Address(cpu, ref op, out uint address);
                if (status < 0)
                    return status;
                status = ReadData(cpu, address, DATA, bits);
                if (status < 0)
                    return status;
                value = bits == 8 ? cpu.GPr[DATA].u8 : cpu.GPr[DATA].u16;
            }

            uint mask = bits == 8 ? 0xFFu : 0xFFFFu;
            uint sign = bits == 8 ? 0x80u : 0x8000u;
            value &= mask;
            cpu.GPr[Y].u16 = (ushort)value;
            SetNZ(cpu, value, bits);
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- LSR
        public static int _ASM_LSR(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_M) != 0 ? 8 : 16;
            uint mask = bits == 8 ? 0xFFu : 0xFFFFu;
            uint sign = bits == 8 ? 0x80u : 0x8000u;
            bool accumulator = OpcodeAddressModes[cpu.runState->Opcode] == MODE_ACC;
            uint value;
            uint address = 0;
            int status;

            if (accumulator)
            {
                value = bits == 8 ? cpu.GPr[A].u8 : cpu.GPr[A].u16;
            }
            else
            {
                status = Address(cpu, ref op, out address);
                if (status < 0)
                    return status;
                status = ReadData(cpu, address, DATA, bits);
                if (status < 0)
                    return status;
                value = bits == 8 ? cpu.GPr[DATA].u8 : cpu.GPr[DATA].u16;
            }
            uint result = value >> 1;
            *cpu.P &= unchecked((byte)~FLAG_C);
            if ((value & 1) != 0)
                *cpu.P |= FLAG_C;
            SetNZ(cpu, result, bits);

            if (accumulator)
            {
                if (bits == 8)
                    cpu.GPr[A].u8 = (byte)result;
                else
                    cpu.GPr[A].u16 = (ushort)result;
                return 0;
            }

            cpu.GPr[DATA].u16 = (ushort)result;
            return WriteData(cpu, address, DATA, bits);
        }

        //---------------------------------------------------------------------------------------------------------- MVN
        public static int _ASM_MVN(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            byte sourceBank = (byte)op.Reg0;
            byte destBank = (byte)op.Reg1;
            *cpu.DBR = destBank;
            uint source = ((uint)sourceBank << 16) | cpu.GPr[X].u16;
            uint destination = ((uint)destBank << 16) | cpu.GPr[Y].u16;

            int status = cpu.bus.Read_SCPU(cpu, source, DATA, 8);
            if (status < 0)
                return status;
            status = cpu.bus.Write_SCPU(cpu, destination, DATA, 8);
            if (status < 0)
                return status;

            cpu.GPr[X].u16 = (ushort)(cpu.GPr[X].u16 + (1));
            cpu.GPr[Y].u16 = (ushort)(cpu.GPr[Y].u16 + (1));
            if ((*cpu.P & FLAG_X) != 0)
            {
                cpu.GPr[X].u8H = 0;
                cpu.GPr[Y].u8H = 0;
            }
            cpu.GPr[A].u16--;
            if (cpu.GPr[A].u16 != 0xFFFF)
                cpu.GPr[PC].u16 -= (ushort)op.Width;
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- MVP
        public static int _ASM_MVP(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            byte sourceBank = (byte)op.Reg0;
            byte destBank = (byte)op.Reg1;
            *cpu.DBR = destBank;
            uint source = ((uint)sourceBank << 16) | cpu.GPr[X].u16;
            uint destination = ((uint)destBank << 16) | cpu.GPr[Y].u16;

            int status = cpu.bus.Read_SCPU(cpu, source, DATA, 8);
            if (status < 0)
                return status;
            status = cpu.bus.Write_SCPU(cpu, destination, DATA, 8);
            if (status < 0)
                return status;

            cpu.GPr[X].u16 = (ushort)(cpu.GPr[X].u16 + (-1));
            cpu.GPr[Y].u16 = (ushort)(cpu.GPr[Y].u16 + (-1));
            if ((*cpu.P & FLAG_X) != 0)
            {
                cpu.GPr[X].u8H = 0;
                cpu.GPr[Y].u8H = 0;
            }
            cpu.GPr[A].u16--;
            if (cpu.GPr[A].u16 != 0xFFFF)
                cpu.GPr[PC].u16 -= (ushort)op.Width;
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- NOP
        public static int _ASM_NOP(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- ORA
        public static int _ASM_ORA(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_M) != 0 ? 8 : 16;
            uint value;
            int status;

            if (OpcodeAddressModes[cpu.runState->Opcode] == MODE_IMM)
            {
                value = op.Reg0;
            }
            else
            {
                status = Address(cpu, ref op, out uint address);
                if (status < 0)
                    return status;
                status = ReadData(cpu, address, DATA, bits);
                if (status < 0)
                    return status;
                value = bits == 8 ? cpu.GPr[DATA].u8 : cpu.GPr[DATA].u16;
            }

            uint mask = bits == 8 ? 0xFFu : 0xFFFFu;
            uint sign = bits == 8 ? 0x80u : 0x8000u;
            value &= mask;
            uint acc = bits == 8 ? cpu.GPr[A].u8 : cpu.GPr[A].u16;
            uint result = (acc | value) & mask;
            if (bits == 8)
                cpu.GPr[A].u8 = (byte)result;
            else
                cpu.GPr[A].u16 = (ushort)result;
            SetNZ(cpu, result, bits);
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- PEA
        public static int _ASM_PEA(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            return Push(cpu, op.Reg0, 16, true);
        }

        //---------------------------------------------------------------------------------------------------------- PEI
        public static int _ASM_PEI(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            uint pointer = (ushort)(cpu.GPr[D].u16 + (byte)op.Reg0);
            int status = ReadPointer(cpu, pointer, 16, false);
            if (status < 0)
                return status;
            return Push(cpu, cpu.GPr[TMP].u16, 16, true);
        }

        //---------------------------------------------------------------------------------------------------------- PER
        public static int _ASM_PER(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            return Push(cpu, (ushort)(cpu.GPr[PC].u16 + (short)op.Reg0), 16, true);
        }

        //---------------------------------------------------------------------------------------------------------- PHA
        public static int _ASM_PHA(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            return Push(cpu, cpu.GPr[A].u16, (*cpu.P & FLAG_M) != 0 ? 8 : 16);
        }

        //---------------------------------------------------------------------------------------------------------- PHB
        public static int _ASM_PHB(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            return Push(cpu, *cpu.DBR, 8);
        }

        //---------------------------------------------------------------------------------------------------------- PHD
        public static int _ASM_PHD(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            return Push(cpu, cpu.GPr[D].u16, 16, true);
        }

        //---------------------------------------------------------------------------------------------------------- PHK
        public static int _ASM_PHK(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            return Push(cpu, *cpu.PBR, 8);
        }

        //---------------------------------------------------------------------------------------------------------- PHP
        public static int _ASM_PHP(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            return Push(cpu, *cpu.P, 8);
        }

        //---------------------------------------------------------------------------------------------------------- PHX
        public static int _ASM_PHX(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            return Push(cpu, cpu.GPr[X].u16, (*cpu.P & FLAG_X) != 0 ? 8 : 16);
        }

        //---------------------------------------------------------------------------------------------------------- PHY
        public static int _ASM_PHY(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            return Push(cpu, cpu.GPr[Y].u16, (*cpu.P & FLAG_X) != 0 ? 8 : 16);
        }

        //---------------------------------------------------------------------------------------------------------- PLA
        public static int _ASM_PLA(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_M) != 0 ? 8 : 16;
            int status = Pull(cpu, bits);
            if (status < 0)
                return status;
            if (bits == 8)
                cpu.GPr[A].u8 = cpu.GPr[DATA].u8;
            else
                cpu.GPr[A].u16 = cpu.GPr[DATA].u16;
            SetNZ(cpu, cpu.GPr[DATA].u16, bits);
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- PLB
        public static int _ASM_PLB(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = 8;
            int status = Pull(cpu, bits, true);
            if (status < 0)
                return status;
            *cpu.DBR = (byte)cpu.GPr[DATA].u8;
            SetNZ(cpu, cpu.GPr[DATA].u16, bits);
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- PLD
        public static int _ASM_PLD(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = 16;
            int status = Pull(cpu, bits, true);
            if (status < 0)
                return status;
            cpu.GPr[D].u16 = cpu.GPr[DATA].u16;
            SetNZ(cpu, cpu.GPr[DATA].u16, bits);
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- PLP
        public static int _ASM_PLP(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = 8;
            int status = Pull(cpu, bits);
            if (status < 0)
                return status;
            *cpu.P = (byte)cpu.GPr[DATA].u8;
            if (cpu.runState->Emulation)
                *cpu.P |= FLAG_M | FLAG_X;
            if ((*cpu.P & FLAG_X) != 0)
            {
                cpu.GPr[X].u8H = 0;
                cpu.GPr[Y].u8H = 0;
            }
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- PLX
        public static int _ASM_PLX(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_X) != 0 ? 8 : 16;
            int status = Pull(cpu, bits);
            if (status < 0)
                return status;
            cpu.GPr[X].u16 = cpu.GPr[DATA].u16;
            SetNZ(cpu, cpu.GPr[DATA].u16, bits);
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- PLY
        public static int _ASM_PLY(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_X) != 0 ? 8 : 16;
            int status = Pull(cpu, bits);
            if (status < 0)
                return status;
            cpu.GPr[Y].u16 = cpu.GPr[DATA].u16;
            SetNZ(cpu, cpu.GPr[DATA].u16, bits);
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- REP
        public static int _ASM_REP(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            byte previous = *cpu.P;
            *cpu.P &= unchecked((byte)~(byte)op.Reg0);
            if (cpu.runState->Emulation)
                *cpu.P |= FLAG_M | FLAG_X;
            if ((previous & FLAG_X) == 0 && (*cpu.P & FLAG_X) != 0)
            {
                cpu.GPr[X].u8H = 0;
                cpu.GPr[Y].u8H = 0;
            }
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- ROL
        public static int _ASM_ROL(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_M) != 0 ? 8 : 16;
            uint mask = bits == 8 ? 0xFFu : 0xFFFFu;
            uint sign = bits == 8 ? 0x80u : 0x8000u;
            bool accumulator = OpcodeAddressModes[cpu.runState->Opcode] == MODE_ACC;
            uint value;
            uint address = 0;
            int status;

            if (accumulator)
            {
                value = bits == 8 ? cpu.GPr[A].u8 : cpu.GPr[A].u16;
            }
            else
            {
                status = Address(cpu, ref op, out address);
                if (status < 0)
                    return status;
                status = ReadData(cpu, address, DATA, bits);
                if (status < 0)
                    return status;
                value = bits == 8 ? cpu.GPr[DATA].u8 : cpu.GPr[DATA].u16;
            }
            uint carry = (uint)(*cpu.P & FLAG_C);
            uint result = ((value << 1) | carry) & mask;
            *cpu.P &= unchecked((byte)~FLAG_C);
            if ((value & sign) != 0)
                *cpu.P |= FLAG_C;
            SetNZ(cpu, result, bits);

            if (accumulator)
            {
                if (bits == 8)
                    cpu.GPr[A].u8 = (byte)result;
                else
                    cpu.GPr[A].u16 = (ushort)result;
                return 0;
            }

            cpu.GPr[DATA].u16 = (ushort)result;
            return WriteData(cpu, address, DATA, bits);
        }

        //---------------------------------------------------------------------------------------------------------- ROR
        public static int _ASM_ROR(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_M) != 0 ? 8 : 16;
            uint mask = bits == 8 ? 0xFFu : 0xFFFFu;
            uint sign = bits == 8 ? 0x80u : 0x8000u;
            bool accumulator = OpcodeAddressModes[cpu.runState->Opcode] == MODE_ACC;
            uint value;
            uint address = 0;
            int status;

            if (accumulator)
            {
                value = bits == 8 ? cpu.GPr[A].u8 : cpu.GPr[A].u16;
            }
            else
            {
                status = Address(cpu, ref op, out address);
                if (status < 0)
                    return status;
                status = ReadData(cpu, address, DATA, bits);
                if (status < 0)
                    return status;
                value = bits == 8 ? cpu.GPr[DATA].u8 : cpu.GPr[DATA].u16;
            }
            uint carry = (uint)(*cpu.P & FLAG_C);
            uint result = (value >> 1) | (carry << (bits - 1));
            *cpu.P &= unchecked((byte)~FLAG_C);
            if ((value & 1) != 0)
                *cpu.P |= FLAG_C;
            SetNZ(cpu, result, bits);

            if (accumulator)
            {
                if (bits == 8)
                    cpu.GPr[A].u8 = (byte)result;
                else
                    cpu.GPr[A].u16 = (ushort)result;
                return 0;
            }

            cpu.GPr[DATA].u16 = (ushort)result;
            return WriteData(cpu, address, DATA, bits);
        }

        //---------------------------------------------------------------------------------------------------------- RTI
        public static int _ASM_RTI(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int status = Pull(cpu, 8);
            if (status < 0)
                return status;
            *cpu.P = cpu.GPr[DATA].u8;
            if (cpu.runState->Emulation)
                *cpu.P |= FLAG_M | FLAG_X;
            if ((*cpu.P & FLAG_X) != 0)
            {
                cpu.GPr[X].u8H = 0;
                cpu.GPr[Y].u8H = 0;
            }
            status = Pull(cpu, 16);
            if (status < 0)
                return status;
            ushort target = cpu.GPr[DATA].u16;
            if (!cpu.runState->Emulation)
            {
                status = Pull(cpu, 8);
                if (status < 0)
                    return status;
                *cpu.PBR = cpu.GPr[DATA].u8;
            }
            cpu.GPr[PC].u16 = target;
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- RTL
        public static int _ASM_RTL(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int status = Pull(cpu, 16, true);
            if (status < 0)
                return status;
            ushort target = (ushort)(cpu.GPr[DATA].u16 + 1);
            status = Pull(cpu, 8, true);
            if (status < 0)
                return status;
            *cpu.PBR = cpu.GPr[DATA].u8;
            cpu.GPr[PC].u16 = target;
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- RTS
        public static int _ASM_RTS(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int status = Pull(cpu, 16);
            if (status < 0)
                return status;
            cpu.GPr[PC].u16 = (ushort)(cpu.GPr[DATA].u16 + 1);
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- SBC
        public static int _ASM_SBC(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_M) != 0 ? 8 : 16;
            uint value;
            int status;

            if (OpcodeAddressModes[cpu.runState->Opcode] == MODE_IMM)
            {
                value = op.Reg0;
            }
            else
            {
                status = Address(cpu, ref op, out uint address);
                if (status < 0)
                    return status;
                status = ReadData(cpu, address, DATA, bits);
                if (status < 0)
                    return status;
                value = bits == 8 ? cpu.GPr[DATA].u8 : cpu.GPr[DATA].u16;
            }

            uint mask = bits == 8 ? 0xFFu : 0xFFFFu;
            uint sign = bits == 8 ? 0x80u : 0x8000u;
            value &= mask;
            uint left = bits == 8 ? cpu.GPr[A].u8 : cpu.GPr[A].u16;
            uint carry = (uint)(*cpu.P & FLAG_C);
            uint operand = value ^ mask;
            uint sum = left + operand + carry;
            uint result = sum & mask;

            *cpu.P &= unchecked((byte)~(FLAG_C | FLAG_V));
            if (sum > mask)
                *cpu.P |= FLAG_C;
            if (((~(left ^ operand) & (left ^ result)) & sign) != 0)
                *cpu.P |= FLAG_V;

            if ((*cpu.P & FLAG_D) != 0)
                result = DecimalArithmetic(cpu, left, value, carry, bits, true);

            if (bits == 8)
                cpu.GPr[A].u8 = (byte)result;
            else
                cpu.GPr[A].u16 = (ushort)result;
            SetNZ(cpu, result, bits);
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- SEC
        public static int _ASM_SEC(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            *cpu.P |= FLAG_C;
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- SED
        public static int _ASM_SED(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            *cpu.P |= FLAG_D;
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- SEI
        public static int _ASM_SEI(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            *cpu.P |= FLAG_I;
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- SEP
        public static int _ASM_SEP(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            byte previous = *cpu.P;
            *cpu.P |= (byte)op.Reg0;

            if ((previous & FLAG_X) == 0 && (*cpu.P & FLAG_X) != 0)
            {
                cpu.GPr[X].u8H = 0;
                cpu.GPr[Y].u8H = 0;
            }

            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- STA
        public static int _ASM_STA(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_M) != 0 ? 8 : 16;
            int status = Address(cpu, ref op, out uint address);
            if (status < 0)
                return status;
            return WriteData(cpu, address, A, bits);
        }

        //---------------------------------------------------------------------------------------------------------- STP
        public static int _ASM_STP(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            cpu.runState->Stopped = true;
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- STX
        public static int _ASM_STX(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_X) != 0 ? 8 : 16;
            int status = Address(cpu, ref op, out uint address);
            if (status < 0)
                return status;
            return WriteData(cpu, address, X, bits);
        }

        //---------------------------------------------------------------------------------------------------------- STY
        public static int _ASM_STY(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_X) != 0 ? 8 : 16;
            int status = Address(cpu, ref op, out uint address);
            if (status < 0)
                return status;
            return WriteData(cpu, address, Y, bits);
        }

        //---------------------------------------------------------------------------------------------------------- STZ
        public static int _ASM_STZ(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_M) != 0 ? 8 : 16;
            int status = Address(cpu, ref op, out uint address);
            if (status < 0)
                return status;
            cpu.GPr[DATA].u16 = 0;
            return WriteData(cpu, address, DATA, bits);
        }

        //---------------------------------------------------------------------------------------------------------- TAX
        public static int _ASM_TAX(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_X) != 0 ? 8 : 16;
            ushort value = bits == 8 ? cpu.GPr[A].u8 : cpu.GPr[A].u16;
            cpu.GPr[X].u16 = value;
            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z));

            if (value == 0)
                *cpu.P |= FLAG_Z;
            if ((value & (bits == 8 ? 0x80 : 0x8000)) != 0)
                *cpu.P |= FLAG_N;

            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- TAY
        public static int _ASM_TAY(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_X) != 0 ? 8 : 16;
            ushort value = bits == 8 ? cpu.GPr[A].u8 : cpu.GPr[A].u16;
            cpu.GPr[Y].u16 = value;
            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z));

            if (value == 0)
                *cpu.P |= FLAG_Z;
            if ((value & (bits == 8 ? 0x80 : 0x8000)) != 0)
                *cpu.P |= FLAG_N;

            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- TCD
        public static int _ASM_TCD(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            ushort value = cpu.GPr[A].u16;
            cpu.GPr[D].u16 = value;
            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z));

            if (value == 0)
                *cpu.P |= FLAG_Z;
            if ((value & 0x8000) != 0)
                *cpu.P |= FLAG_N;

            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- TCS
        public static int _ASM_TCS(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            cpu.GPr[S].u16 = cpu.GPr[A].u16;

            if (cpu.runState->Emulation)
                cpu.GPr[S].u8H = 1;

            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- TDC
        public static int _ASM_TDC(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            ushort value = cpu.GPr[D].u16;
            cpu.GPr[A].u16 = value;
            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z));

            if (value == 0)
                *cpu.P |= FLAG_Z;
            if ((value & 0x8000) != 0)
                *cpu.P |= FLAG_N;

            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- TRB
        public static int _ASM_TRB(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_M) != 0 ? 8 : 16;
            uint mask = bits == 8 ? 0xFFu : 0xFFFFu;
            uint sign = bits == 8 ? 0x80u : 0x8000u;
            bool accumulator = OpcodeAddressModes[cpu.runState->Opcode] == MODE_ACC;
            uint value;
            uint address = 0;
            int status;

            if (accumulator)
            {
                value = bits == 8 ? cpu.GPr[A].u8 : cpu.GPr[A].u16;
            }
            else
            {
                status = Address(cpu, ref op, out address);
                if (status < 0)
                    return status;
                status = ReadData(cpu, address, DATA, bits);
                if (status < 0)
                    return status;
                value = bits == 8 ? cpu.GPr[DATA].u8 : cpu.GPr[DATA].u16;
            }
            uint acc = bits == 8 ? cpu.GPr[A].u8 : cpu.GPr[A].u16;
            *cpu.P &= unchecked((byte)~FLAG_Z);
            if ((acc & value) == 0)
                *cpu.P |= FLAG_Z;
            uint result = value & ~acc;

            if (accumulator)
            {
                if (bits == 8)
                    cpu.GPr[A].u8 = (byte)result;
                else
                    cpu.GPr[A].u16 = (ushort)result;
                return 0;
            }

            cpu.GPr[DATA].u16 = (ushort)result;
            return WriteData(cpu, address, DATA, bits);
        }

        //---------------------------------------------------------------------------------------------------------- TSB
        public static int _ASM_TSB(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_M) != 0 ? 8 : 16;
            uint mask = bits == 8 ? 0xFFu : 0xFFFFu;
            uint sign = bits == 8 ? 0x80u : 0x8000u;
            bool accumulator = OpcodeAddressModes[cpu.runState->Opcode] == MODE_ACC;
            uint value;
            uint address = 0;
            int status;

            if (accumulator)
            {
                value = bits == 8 ? cpu.GPr[A].u8 : cpu.GPr[A].u16;
            }
            else
            {
                status = Address(cpu, ref op, out address);
                if (status < 0)
                    return status;
                status = ReadData(cpu, address, DATA, bits);
                if (status < 0)
                    return status;
                value = bits == 8 ? cpu.GPr[DATA].u8 : cpu.GPr[DATA].u16;
            }
            uint acc = bits == 8 ? cpu.GPr[A].u8 : cpu.GPr[A].u16;
            *cpu.P &= unchecked((byte)~FLAG_Z);
            if ((acc & value) == 0)
                *cpu.P |= FLAG_Z;
            uint result = value | acc;

            if (accumulator)
            {
                if (bits == 8)
                    cpu.GPr[A].u8 = (byte)result;
                else
                    cpu.GPr[A].u16 = (ushort)result;
                return 0;
            }

            cpu.GPr[DATA].u16 = (ushort)result;
            return WriteData(cpu, address, DATA, bits);
        }

        //---------------------------------------------------------------------------------------------------------- TSC
        public static int _ASM_TSC(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            ushort value = cpu.GPr[S].u16;
            cpu.GPr[A].u16 = value;
            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z));

            if (value == 0)
                *cpu.P |= FLAG_Z;
            if ((value & 0x8000) != 0)
                *cpu.P |= FLAG_N;

            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- TSX
        public static int _ASM_TSX(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_X) != 0 ? 8 : 16;
            ushort value = bits == 8 ? cpu.GPr[S].u8 : cpu.GPr[S].u16;
            cpu.GPr[X].u16 = value;
            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z));

            if (value == 0)
                *cpu.P |= FLAG_Z;
            if ((value & (bits == 8 ? 0x80 : 0x8000)) != 0)
                *cpu.P |= FLAG_N;

            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- TXA
        public static int _ASM_TXA(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_M) != 0 ? 8 : 16;
            ushort value = bits == 8 ? cpu.GPr[X].u8 : cpu.GPr[X].u16;

            if (bits == 8)
                cpu.GPr[A].u8 = (byte)value;
            else
                cpu.GPr[A].u16 = value;

            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z));
            if (value == 0)
                *cpu.P |= FLAG_Z;
            if ((value & (bits == 8 ? 0x80 : 0x8000)) != 0)
                *cpu.P |= FLAG_N;

            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- TXS
        public static int _ASM_TXS(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            if (cpu.runState->Emulation)
            {
                cpu.GPr[S].u8 = cpu.GPr[X].u8;
                cpu.GPr[S].u8H = 1;
            }
            else
            {
                cpu.GPr[S].u16 = cpu.GPr[X].u16;
            }

            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- TXY
        public static int _ASM_TXY(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_X) != 0 ? 8 : 16;
            ushort value = bits == 8 ? cpu.GPr[X].u8 : cpu.GPr[X].u16;
            cpu.GPr[Y].u16 = value;
            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z));

            if (value == 0)
                *cpu.P |= FLAG_Z;
            if ((value & (bits == 8 ? 0x80 : 0x8000)) != 0)
                *cpu.P |= FLAG_N;

            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- TYA
        public static int _ASM_TYA(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_M) != 0 ? 8 : 16;
            ushort value = bits == 8 ? cpu.GPr[Y].u8 : cpu.GPr[Y].u16;

            if (bits == 8)
                cpu.GPr[A].u8 = (byte)value;
            else
                cpu.GPr[A].u16 = value;

            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z));
            if (value == 0)
                *cpu.P |= FLAG_Z;
            if ((value & (bits == 8 ? 0x80 : 0x8000)) != 0)
                *cpu.P |= FLAG_N;

            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- TYX
        public static int _ASM_TYX(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            int bits = (*cpu.P & FLAG_X) != 0 ? 8 : 16;
            ushort value = bits == 8 ? cpu.GPr[Y].u8 : cpu.GPr[Y].u16;
            cpu.GPr[X].u16 = value;
            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z));

            if (value == 0)
                *cpu.P |= FLAG_Z;
            if ((value & (bits == 8 ? 0x80 : 0x8000)) != 0)
                *cpu.P |= FLAG_N;

            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- WAI
        public static int _ASM_WAI(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            cpu.runState->Waiting = true;
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- WDM
        public static int _ASM_WDM(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- XBA
        public static int _ASM_XBA(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            byte low = cpu.GPr[A].u8;
            cpu.GPr[A].u8 = cpu.GPr[A].u8H;
            cpu.GPr[A].u8H = low;
            *cpu.P &= unchecked((byte)~(FLAG_N | FLAG_Z));

            if (cpu.GPr[A].u8 == 0)
                *cpu.P |= FLAG_Z;
            if ((cpu.GPr[A].u8 & 0x80) != 0)
                *cpu.P |= FLAG_N;

            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- XCE
        public static int _ASM_XCE(SCPU cpu, ref W65C816.ICacheEntry op)
        {
            bool carry = (*cpu.P & FLAG_C) != 0;

            if (cpu.runState->Emulation)
                *cpu.P |= FLAG_C;
            else
                *cpu.P &= unchecked((byte)~FLAG_C);

            cpu.runState->Emulation = carry;

            if (carry)
            {
                *cpu.P |= FLAG_M | FLAG_X;
                cpu.GPr[S].u8H = 0x01;
                cpu.GPr[X].u8H = 0;
                cpu.GPr[Y].u8H = 0;
            }

            return 0;
        }

    }
}
