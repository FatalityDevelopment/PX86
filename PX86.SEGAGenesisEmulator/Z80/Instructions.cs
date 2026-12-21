using ISA = PX86.Z80;
using System.Numerics;

namespace PX86.SEGAGenesisEmulator.Z80
{
    public unsafe partial class Z80
    {
        private static int _ASM_LD(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            int form = instruction.Form & 31;
            int indexPair = (instruction.Form & 32) != 0 ? IX : (instruction.Form & 64) != 0 ? IY : HL;
            switch (form)
            {
                case 0:
                {
                    if (indexPair != HL && (instruction.Reg0 == 6 || instruction.Reg1 == 6))
                        cpu.instructionClocks += 5;
                    int highLow = instruction.Reg0 == 6 || instruction.Reg1 == 6 ? HL : indexPair;
                    int valueReg = (int)(instruction.Reg1);
                    byte value;
                    ushort valueAddress = 0;
                    switch (valueReg)
                    {
                        case 0:
                            value = cpu.GPr[BC].u8H;
                            break;
                        case 1:
                            value = cpu.GPr[BC].u8;
                            break;
                        case 2:
                            value = cpu.GPr[DE].u8H;
                            break;
                        case 3:
                            value = cpu.GPr[DE].u8;
                            break;
                        case 4:
                            value = cpu.GPr[highLow].u8H;
                            break;
                        case 5:
                            value = cpu.GPr[highLow].u8;
                            break;
                        case 6:
                            valueAddress = unchecked((ushort)(cpu.GPr[indexPair].u16 + (sbyte)(instruction.Reg2)));
                            cpu.instructionClocks += 3;
                            int status = cpu.tlb.TLB_Read(valueAddress, 8, out uint data);
                            if (status < 0)
                                return status;
                            value = (byte)data;
                            break;
                        default:
                            value = cpu.GPr[AF].u8H;
                            break;
                    }
                    switch (instruction.Reg0)
                    {
                        case 0:
                            cpu.GPr[BC].u8H = (byte)(value);
                            break;
                        case 1:
                            cpu.GPr[BC].u8 = (byte)(value);
                            break;
                        case 2:
                            cpu.GPr[DE].u8H = (byte)(value);
                            break;
                        case 3:
                            cpu.GPr[DE].u8 = (byte)(value);
                            break;
                        case 4:
                            cpu.GPr[highLow].u8H = (byte)(value);
                            break;
                        case 5:
                            cpu.GPr[highLow].u8 = (byte)(value);
                            break;
                        case 6:
                            cpu.instructionClocks += 3;
                            int status = cpu.tlb.TLB_Write(unchecked((ushort)(cpu.GPr[indexPair].u16 + (sbyte)(instruction.Reg2))), 8, (byte)(value));
                            if (status < 0)
                                return status;
                            break;
                        default:
                            cpu.GPr[AF].u8H = (byte)(value);
                            break;
                    }
                    break;
                }
                case 1:
                {
                    int pair = instruction.Reg0 switch
                    {
                        0 => BC,
                        1 => DE,
                        2 => indexPair,
                        _ => SP
                    };
                    cpu.GPr[pair].u16 = (ushort)instruction.Reg1;
                    break;
                }
                case 2:
                {
                    ushort address = cpu.GPr[instruction.Reg0 == 0 ? BC : DE].u16;
                    cpu.instructionClocks += 3;
                    int writeStatus = cpu.tlb.TLB_Write(address, 8, (byte)(cpu.GPr[AF].u8H));
                    if (writeStatus < 0)
                        return writeStatus;
                    break;
                }
                case 3:
                {
                    ushort address = cpu.GPr[instruction.Reg0 == 0 ? BC : DE].u16;
                    cpu.instructionClocks += 3;
                    int readStatus = cpu.tlb.TLB_Read(address, 8, out uint value);
                    if (readStatus < 0)
                        return readStatus;
                    cpu.GPr[AF].u8H = (byte)value;
                    break;
                }
                case 4:
                {
                    ushort address = (ushort)instruction.Reg0;
                    uint value = cpu.GPr[indexPair].u16;
                    cpu.instructionClocks += 3;
                    int writeStatus = cpu.tlb.TLB_Write(address, 8, (byte)(value));
                    if (writeStatus < 0)
                        return writeStatus;
                    cpu.instructionClocks += 3;
                    writeStatus = cpu.tlb.TLB_Write(unchecked((ushort)(address + 1)), 8, (byte)(value >> 8));
                    if (writeStatus < 0)
                        return writeStatus;
                    break;
                }
                case 5:
                {
                    ushort address = (ushort)instruction.Reg0;
                    cpu.instructionClocks += 3;
                    int readStatus = cpu.tlb.TLB_Read(address, 8, out uint value);
                    if (readStatus < 0)
                        return readStatus;
                    cpu.instructionClocks += 3;
                    readStatus = cpu.tlb.TLB_Read(unchecked((ushort)(address + 1)), 8, out uint high);
                    if (readStatus < 0)
                        return readStatus;
                    value |= high << 8;
                    cpu.GPr[indexPair].u16 = (ushort)value;
                    break;
                }
                case 6:
                {
                    cpu.instructionClocks += 3;
                    int writeStatus = cpu.tlb.TLB_Write((ushort)instruction.Reg0, 8, (byte)(cpu.GPr[AF].u8H));
                    if (writeStatus < 0)
                        return writeStatus;
                    break;
                }
                case 7:
                {
                    cpu.instructionClocks += 3;
                    int readStatus = cpu.tlb.TLB_Read((ushort)instruction.Reg0, 8, out uint value);
                    if (readStatus < 0)
                        return readStatus;
                    cpu.GPr[AF].u8H = (byte)value;
                    break;
                }
                case 8:
                {
                    int pair = instruction.Reg0 switch
                    {
                        0 => BC,
                        1 => DE,
                        2 => indexPair,
                        _ => SP
                    };
                    ushort address = (ushort)instruction.Reg1;
                    uint value = cpu.GPr[pair].u16;
                    cpu.instructionClocks += 3;
                    int writeStatus = cpu.tlb.TLB_Write(address, 8, (byte)(value));
                    if (writeStatus < 0)
                        return writeStatus;
                    cpu.instructionClocks += 3;
                    writeStatus = cpu.tlb.TLB_Write(unchecked((ushort)(address + 1)), 8, (byte)(value >> 8));
                    if (writeStatus < 0)
                        return writeStatus;
                    break;
                }
                case 9:
                {
                    int pair = instruction.Reg0 switch
                    {
                        0 => BC,
                        1 => DE,
                        2 => indexPair,
                        _ => SP
                    };
                    ushort address = (ushort)instruction.Reg1;
                    cpu.instructionClocks += 3;
                    int readStatus = cpu.tlb.TLB_Read(address, 8, out uint value);
                    if (readStatus < 0)
                        return readStatus;
                    cpu.instructionClocks += 3;
                    readStatus = cpu.tlb.TLB_Read(unchecked((ushort)(address + 1)), 8, out uint high);
                    if (readStatus < 0)
                        return readStatus;
                    value |= high << 8;
                    cpu.GPr[pair].u16 = (ushort)value;
                    break;
                }
                case 10:
                    cpu.instructionClocks++;
                    cpu.GPr[IR].u8H = cpu.GPr[AF].u8H;
                    break;
                case 11:
                    cpu.instructionClocks++;
                    cpu.GPr[IR].u8 = cpu.GPr[AF].u8H;
                    break;
                case 12:
                case 13:
                {
                    cpu.instructionClocks++;
                    byte value = form == 12 ? cpu.GPr[IR].u8H : cpu.GPr[IR].u8;
                    cpu.GPr[AF].u8H = value;
                    cpu.GPr[AF].u8 = (byte)((cpu.GPr[AF].u8 & FLAG_C) |
                        (value & (FLAG_S | FLAG_Y | FLAG_X)) |
                        (value == 0 ? FLAG_Z : 0) |
                        (*cpu.IFF2 != 0 ? FLAG_PV : 0));
                    break;
                }
                case 14:
                {
                    bool indexed = instruction.Reg0 == 6 && indexPair != HL;
                    if (indexed)
                        cpu.instructionClocks += 2;
                    byte value = (byte)(indexed ? instruction.Reg2 : instruction.Reg1);
                    switch (instruction.Reg0)
                    {
                        case 0:
                            cpu.GPr[BC].u8H = (byte)(value);
                            break;
                        case 1:
                            cpu.GPr[BC].u8 = (byte)(value);
                            break;
                        case 2:
                            cpu.GPr[DE].u8H = (byte)(value);
                            break;
                        case 3:
                            cpu.GPr[DE].u8 = (byte)(value);
                            break;
                        case 4:
                            cpu.GPr[indexPair].u8H = (byte)(value);
                            break;
                        case 5:
                            cpu.GPr[indexPair].u8 = (byte)(value);
                            break;
                        case 6:
                            cpu.instructionClocks += 3;
                            int status = cpu.tlb.TLB_Write(unchecked((ushort)(cpu.GPr[indexPair].u16 + (sbyte)(indexed ? instruction.Reg1 : 0))), 8, (byte)(value));
                            if (status < 0)
                                return status;
                            break;
                        default:
                            cpu.GPr[AF].u8H = (byte)(value);
                            break;
                    }
                    break;
                }
                case 15:
                    cpu.instructionClocks += 2;
                    cpu.GPr[SP].u16 = cpu.GPr[indexPair].u16;
                    break;
                default:
                    return -1;
            }
            return 0;
        }

        private static int _ASM_INC(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            int form = instruction.Form & 31;
            int indexPair = (instruction.Form & 32) != 0 ? IX : (instruction.Form & 64) != 0 ? IY : HL;
            if (form == 1)
            {
                cpu.instructionClocks += 2;
                int pair = instruction.Reg0 switch
                {
                    0 => BC,
                    1 => DE,
                    2 => indexPair,
                    _ => SP
                };
                cpu.GPr[pair].u16++;
                return 0;
            }
            if (instruction.Reg0 == 6)
                cpu.instructionClocks += indexPair == HL ? 1 : 6;
            int oldReg = (int)(instruction.Reg0);
            byte old;
            ushort oldAddress = 0;
            switch (oldReg)
            {
                case 0:
                    old = cpu.GPr[BC].u8H;
                    break;
                case 1:
                    old = cpu.GPr[BC].u8;
                    break;
                case 2:
                    old = cpu.GPr[DE].u8H;
                    break;
                case 3:
                    old = cpu.GPr[DE].u8;
                    break;
                case 4:
                    old = cpu.GPr[indexPair].u8H;
                    break;
                case 5:
                    old = cpu.GPr[indexPair].u8;
                    break;
                case 6:
                    oldAddress = unchecked((ushort)(cpu.GPr[indexPair].u16 + (sbyte)(instruction.Reg1)));
                    cpu.instructionClocks += 3;
                    int status = cpu.tlb.TLB_Read(oldAddress, 8, out uint data);
                    if (status < 0)
                        return status;
                    old = (byte)data;
                    break;
                default:
                    old = cpu.GPr[AF].u8H;
                    break;
            }
            byte value = unchecked((byte)(old + 1));
            cpu.GPr[AF].u8 = (byte)((cpu.GPr[AF].u8 & FLAG_C) |
                (value & (FLAG_S | FLAG_Y | FLAG_X)) |
                (value == 0 ? FLAG_Z : 0) |
                ((old & 15) == 15 ? FLAG_H : 0) |
                (old == 127 ? FLAG_PV : 0) |
                0);
            switch (instruction.Reg0)
            {
                case 0:
                    cpu.GPr[BC].u8H = (byte)(value);
                    break;
                case 1:
                    cpu.GPr[BC].u8 = (byte)(value);
                    break;
                case 2:
                    cpu.GPr[DE].u8H = (byte)(value);
                    break;
                case 3:
                    cpu.GPr[DE].u8 = (byte)(value);
                    break;
                case 4:
                    cpu.GPr[indexPair].u8H = (byte)(value);
                    break;
                case 5:
                    cpu.GPr[indexPair].u8 = (byte)(value);
                    break;
                case 6:
                    cpu.instructionClocks += 3;
                    int status = cpu.tlb.TLB_Write(oldAddress, 8, (byte)(value));
                    if (status < 0)
                        return status;
                    break;
                default:
                    cpu.GPr[AF].u8H = (byte)(value);
                    break;
            }
            return 0;
        }

        private static int _ASM_DEC(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            int form = instruction.Form & 31;
            int indexPair = (instruction.Form & 32) != 0 ? IX : (instruction.Form & 64) != 0 ? IY : HL;
            if (form == 1)
            {
                cpu.instructionClocks += 2;
                int pair = instruction.Reg0 switch
                {
                    0 => BC,
                    1 => DE,
                    2 => indexPair,
                    _ => SP
                };
                cpu.GPr[pair].u16--;
                return 0;
            }
            if (instruction.Reg0 == 6)
                cpu.instructionClocks += indexPair == HL ? 1 : 6;
            int oldReg = (int)(instruction.Reg0);
            byte old;
            ushort oldAddress = 0;
            switch (oldReg)
            {
                case 0:
                    old = cpu.GPr[BC].u8H;
                    break;
                case 1:
                    old = cpu.GPr[BC].u8;
                    break;
                case 2:
                    old = cpu.GPr[DE].u8H;
                    break;
                case 3:
                    old = cpu.GPr[DE].u8;
                    break;
                case 4:
                    old = cpu.GPr[indexPair].u8H;
                    break;
                case 5:
                    old = cpu.GPr[indexPair].u8;
                    break;
                case 6:
                    oldAddress = unchecked((ushort)(cpu.GPr[indexPair].u16 + (sbyte)(instruction.Reg1)));
                    cpu.instructionClocks += 3;
                    int status = cpu.tlb.TLB_Read(oldAddress, 8, out uint data);
                    if (status < 0)
                        return status;
                    old = (byte)data;
                    break;
                default:
                    old = cpu.GPr[AF].u8H;
                    break;
            }
            byte value = unchecked((byte)(old - 1));
            cpu.GPr[AF].u8 = (byte)((cpu.GPr[AF].u8 & FLAG_C) |
                (value & (FLAG_S | FLAG_Y | FLAG_X)) |
                (value == 0 ? FLAG_Z : 0) |
                ((old & 15) == 0 ? FLAG_H : 0) |
                (old == 128 ? FLAG_PV : 0) |
                FLAG_N);
            switch (instruction.Reg0)
            {
                case 0:
                    cpu.GPr[BC].u8H = (byte)(value);
                    break;
                case 1:
                    cpu.GPr[BC].u8 = (byte)(value);
                    break;
                case 2:
                    cpu.GPr[DE].u8H = (byte)(value);
                    break;
                case 3:
                    cpu.GPr[DE].u8 = (byte)(value);
                    break;
                case 4:
                    cpu.GPr[indexPair].u8H = (byte)(value);
                    break;
                case 5:
                    cpu.GPr[indexPair].u8 = (byte)(value);
                    break;
                case 6:
                    cpu.instructionClocks += 3;
                    int status = cpu.tlb.TLB_Write(oldAddress, 8, (byte)(value));
                    if (status < 0)
                        return status;
                    break;
                default:
                    cpu.GPr[AF].u8H = (byte)(value);
                    break;
            }
            return 0;
        }

        private static int _ASM_ADD(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            int form = instruction.Form & 31;
            int indexPair = (instruction.Form & 32) != 0 ? IX : (instruction.Form & 64) != 0 ? IY : HL;
            if (form == 2)
            {
                cpu.instructionClocks += 7;
                int pair = instruction.Reg0 switch
                {
                    0 => BC,
                    1 => DE,
                    2 => indexPair,
                    _ => SP
                };
                int a = cpu.GPr[indexPair].u16;
                int b = cpu.GPr[pair].u16;
                int carry = 0;
                int result = a + b + carry;
                ushort value = (ushort)result;
                cpu.GPr[indexPair].u16 = value;
                int flags = (value >> 8) & (FLAG_Y | FLAG_X);
                if (((a ^ b ^ result) & 0x1000) != 0)
                    flags |= FLAG_H;
                if (result < 0 || result > 0xFFFF)
                    flags |= FLAG_C;
                flags |= cpu.GPr[AF].u8 & (FLAG_S | FLAG_Z | FLAG_PV);
                cpu.GPr[AF].u8 = (byte)flags;
                return 0;
            }
            byte operand;
            if (form == 1)
                operand = (byte)instruction.Reg0;
            else
            {
                int sourceReg = (int)(instruction.Reg0);
                byte source;
                ushort sourceAddress = 0;
                switch (sourceReg)
                {
                    case 0:
                        source = cpu.GPr[BC].u8H;
                        break;
                    case 1:
                        source = cpu.GPr[BC].u8;
                        break;
                    case 2:
                        source = cpu.GPr[DE].u8H;
                        break;
                    case 3:
                        source = cpu.GPr[DE].u8;
                        break;
                    case 4:
                        source = cpu.GPr[indexPair].u8H;
                        break;
                    case 5:
                        source = cpu.GPr[indexPair].u8;
                        break;
                    case 6:
                        sourceAddress = unchecked((ushort)(cpu.GPr[indexPair].u16 + (sbyte)(instruction.Reg1)));
                        if (indexPair != HL)
                            cpu.instructionClocks += 5;
                        cpu.instructionClocks += 3;
                        int status = cpu.tlb.TLB_Read(sourceAddress, 8, out uint data);
                        if (status < 0)
                            return status;
                        source = (byte)data;
                        break;
                    default:
                        source = cpu.GPr[AF].u8H;
                        break;
                }
                operand = source;
            }
            int a8 = cpu.GPr[AF].u8H;
            int b8 = operand;
            int carry8 = 0;
            int result8 = a8 + b8 + carry8;
            byte value8 = (byte)result8;
            int flags8 = (value8 & FLAG_S) | (value8 & (FLAG_Y | FLAG_X));
            if (value8 == 0)
                flags8 |= FLAG_Z;
            if (((a8 ^ b8 ^ result8) & 16) != 0)
                flags8 |= FLAG_H;
            if ((~(a8 ^ b8) & (a8 ^ result8) & 128) != 0)
                flags8 |= FLAG_PV;
            if (result8 < 0 || result8 > 255)
                flags8 |= FLAG_C;
            cpu.GPr[AF].u8 = (byte)flags8;
            cpu.GPr[AF].u8H = value8;
            return 0;
        }

        private static int _ASM_ADC(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            int form = instruction.Form & 31;
            int indexPair = (instruction.Form & 32) != 0 ? IX : (instruction.Form & 64) != 0 ? IY : HL;
            if (form == 2)
            {
                cpu.instructionClocks += 7;
                int pair = instruction.Reg0 switch
                {
                    0 => BC,
                    1 => DE,
                    2 => indexPair,
                    _ => SP
                };
                int a = cpu.GPr[indexPair].u16;
                int b = cpu.GPr[pair].u16;
                int carry = cpu.GPr[AF].u8 & FLAG_C;
                int result = a + b + carry;
                ushort value = (ushort)result;
                cpu.GPr[indexPair].u16 = value;
                int flags = (value >> 8) & (FLAG_Y | FLAG_X);
                if (((a ^ b ^ result) & 0x1000) != 0)
                    flags |= FLAG_H;
                if (result < 0 || result > 0xFFFF)
                    flags |= FLAG_C;
                if ((value & 0x8000) != 0)
                    flags |= FLAG_S;
                if (value == 0)
                    flags |= FLAG_Z;
                if ((~(a ^ b) & (a ^ result) & 0x8000) != 0)
                    flags |= FLAG_PV;
                cpu.GPr[AF].u8 = (byte)flags;
                return 0;
            }
            byte operand;
            if (form == 1)
                operand = (byte)instruction.Reg0;
            else
            {
                int sourceReg = (int)(instruction.Reg0);
                byte source;
                ushort sourceAddress = 0;
                switch (sourceReg)
                {
                    case 0:
                        source = cpu.GPr[BC].u8H;
                        break;
                    case 1:
                        source = cpu.GPr[BC].u8;
                        break;
                    case 2:
                        source = cpu.GPr[DE].u8H;
                        break;
                    case 3:
                        source = cpu.GPr[DE].u8;
                        break;
                    case 4:
                        source = cpu.GPr[indexPair].u8H;
                        break;
                    case 5:
                        source = cpu.GPr[indexPair].u8;
                        break;
                    case 6:
                        sourceAddress = unchecked((ushort)(cpu.GPr[indexPair].u16 + (sbyte)(instruction.Reg1)));
                        if (indexPair != HL)
                            cpu.instructionClocks += 5;
                        cpu.instructionClocks += 3;
                        int status = cpu.tlb.TLB_Read(sourceAddress, 8, out uint data);
                        if (status < 0)
                            return status;
                        source = (byte)data;
                        break;
                    default:
                        source = cpu.GPr[AF].u8H;
                        break;
                }
                operand = source;
            }
            int a8 = cpu.GPr[AF].u8H;
            int b8 = operand;
            int carry8 = cpu.GPr[AF].u8 & FLAG_C;
            int result8 = a8 + b8 + carry8;
            byte value8 = (byte)result8;
            int flags8 = (value8 & FLAG_S) | (value8 & (FLAG_Y | FLAG_X));
            if (value8 == 0)
                flags8 |= FLAG_Z;
            if (((a8 ^ b8 ^ result8) & 16) != 0)
                flags8 |= FLAG_H;
            if ((~(a8 ^ b8) & (a8 ^ result8) & 128) != 0)
                flags8 |= FLAG_PV;
            if (result8 < 0 || result8 > 255)
                flags8 |= FLAG_C;
            cpu.GPr[AF].u8 = (byte)flags8;
            cpu.GPr[AF].u8H = value8;
            return 0;
        }

        private static int _ASM_SUB(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            int form = instruction.Form & 31;
            int indexPair = (instruction.Form & 32) != 0 ? IX : (instruction.Form & 64) != 0 ? IY : HL;
            byte operand;
            if (form == 1)
                operand = (byte)instruction.Reg0;
            else
            {
                int sourceReg = (int)(instruction.Reg0);
                byte source;
                ushort sourceAddress = 0;
                switch (sourceReg)
                {
                    case 0:
                        source = cpu.GPr[BC].u8H;
                        break;
                    case 1:
                        source = cpu.GPr[BC].u8;
                        break;
                    case 2:
                        source = cpu.GPr[DE].u8H;
                        break;
                    case 3:
                        source = cpu.GPr[DE].u8;
                        break;
                    case 4:
                        source = cpu.GPr[indexPair].u8H;
                        break;
                    case 5:
                        source = cpu.GPr[indexPair].u8;
                        break;
                    case 6:
                        sourceAddress = unchecked((ushort)(cpu.GPr[indexPair].u16 + (sbyte)(instruction.Reg1)));
                        if (indexPair != HL)
                            cpu.instructionClocks += 5;
                        cpu.instructionClocks += 3;
                        int status = cpu.tlb.TLB_Read(sourceAddress, 8, out uint data);
                        if (status < 0)
                            return status;
                        source = (byte)data;
                        break;
                    default:
                        source = cpu.GPr[AF].u8H;
                        break;
                }
                operand = source;
            }
            int a8 = cpu.GPr[AF].u8H;
            int b8 = operand;
            int carry8 = 0;
            int result8 = a8 - b8 - carry8;
            byte value8 = (byte)result8;
            int flags8 = (value8 & FLAG_S) | (value8 & (FLAG_Y | FLAG_X));
            if (value8 == 0)
                flags8 |= FLAG_Z;
            if (((a8 ^ b8 ^ result8) & 16) != 0)
                flags8 |= FLAG_H;
            if (((a8 ^ b8) & (a8 ^ result8) & 128) != 0)
                flags8 |= FLAG_PV;
            if (result8 < 0 || result8 > 255)
                flags8 |= FLAG_C;
            flags8 |= FLAG_N;
            cpu.GPr[AF].u8 = (byte)flags8;
            cpu.GPr[AF].u8H = value8;
            return 0;
        }

        private static int _ASM_SBC(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            int form = instruction.Form & 31;
            int indexPair = (instruction.Form & 32) != 0 ? IX : (instruction.Form & 64) != 0 ? IY : HL;
            if (form == 2)
            {
                cpu.instructionClocks += 7;
                int pair = instruction.Reg0 switch
                {
                    0 => BC,
                    1 => DE,
                    2 => indexPair,
                    _ => SP
                };
                int a = cpu.GPr[indexPair].u16;
                int b = cpu.GPr[pair].u16;
                int carry = cpu.GPr[AF].u8 & FLAG_C;
                int result = a - b - carry;
                ushort value = (ushort)result;
                cpu.GPr[indexPair].u16 = value;
                int flags = (value >> 8) & (FLAG_Y | FLAG_X);
                if (((a ^ b ^ result) & 0x1000) != 0)
                    flags |= FLAG_H;
                if (result < 0 || result > 0xFFFF)
                    flags |= FLAG_C;
                if ((value & 0x8000) != 0)
                    flags |= FLAG_S;
                if (value == 0)
                    flags |= FLAG_Z;
                if (((a ^ b) & (a ^ result) & 0x8000) != 0)
                    flags |= FLAG_PV;
                flags |= FLAG_N;
                cpu.GPr[AF].u8 = (byte)flags;
                return 0;
            }
            byte operand;
            if (form == 1)
                operand = (byte)instruction.Reg0;
            else
            {
                int sourceReg = (int)(instruction.Reg0);
                byte source;
                ushort sourceAddress = 0;
                switch (sourceReg)
                {
                    case 0:
                        source = cpu.GPr[BC].u8H;
                        break;
                    case 1:
                        source = cpu.GPr[BC].u8;
                        break;
                    case 2:
                        source = cpu.GPr[DE].u8H;
                        break;
                    case 3:
                        source = cpu.GPr[DE].u8;
                        break;
                    case 4:
                        source = cpu.GPr[indexPair].u8H;
                        break;
                    case 5:
                        source = cpu.GPr[indexPair].u8;
                        break;
                    case 6:
                        sourceAddress = unchecked((ushort)(cpu.GPr[indexPair].u16 + (sbyte)(instruction.Reg1)));
                        if (indexPair != HL)
                            cpu.instructionClocks += 5;
                        cpu.instructionClocks += 3;
                        int status = cpu.tlb.TLB_Read(sourceAddress, 8, out uint data);
                        if (status < 0)
                            return status;
                        source = (byte)data;
                        break;
                    default:
                        source = cpu.GPr[AF].u8H;
                        break;
                }
                operand = source;
            }
            int a8 = cpu.GPr[AF].u8H;
            int b8 = operand;
            int carry8 = cpu.GPr[AF].u8 & FLAG_C;
            int result8 = a8 - b8 - carry8;
            byte value8 = (byte)result8;
            int flags8 = (value8 & FLAG_S) | (value8 & (FLAG_Y | FLAG_X));
            if (value8 == 0)
                flags8 |= FLAG_Z;
            if (((a8 ^ b8 ^ result8) & 16) != 0)
                flags8 |= FLAG_H;
            if (((a8 ^ b8) & (a8 ^ result8) & 128) != 0)
                flags8 |= FLAG_PV;
            if (result8 < 0 || result8 > 255)
                flags8 |= FLAG_C;
            flags8 |= FLAG_N;
            cpu.GPr[AF].u8 = (byte)flags8;
            cpu.GPr[AF].u8H = value8;
            return 0;
        }

        private static int _ASM_AND(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            int form = instruction.Form & 31;
            int indexPair = (instruction.Form & 32) != 0 ? IX : (instruction.Form & 64) != 0 ? IY : HL;
            byte operand;
            if (form == 1)
                operand = (byte)instruction.Reg0;
            else
            {
                int sourceReg = (int)(instruction.Reg0);
                byte source;
                ushort sourceAddress = 0;
                switch (sourceReg)
                {
                    case 0:
                        source = cpu.GPr[BC].u8H;
                        break;
                    case 1:
                        source = cpu.GPr[BC].u8;
                        break;
                    case 2:
                        source = cpu.GPr[DE].u8H;
                        break;
                    case 3:
                        source = cpu.GPr[DE].u8;
                        break;
                    case 4:
                        source = cpu.GPr[indexPair].u8H;
                        break;
                    case 5:
                        source = cpu.GPr[indexPair].u8;
                        break;
                    case 6:
                        sourceAddress = unchecked((ushort)(cpu.GPr[indexPair].u16 + (sbyte)(instruction.Reg1)));
                        if (indexPair != HL)
                            cpu.instructionClocks += 5;
                        cpu.instructionClocks += 3;
                        int status = cpu.tlb.TLB_Read(sourceAddress, 8, out uint data);
                        if (status < 0)
                            return status;
                        source = (byte)data;
                        break;
                    default:
                        source = cpu.GPr[AF].u8H;
                        break;
                }
                operand = source;
            }
            int a8 = cpu.GPr[AF].u8H;
            int b8 = operand;
            byte value8 = (byte)(a8 & b8);
            cpu.GPr[AF].u8H = value8;
            cpu.GPr[AF].u8 = (byte)(((value8) & (FLAG_S | FLAG_Y | FLAG_X)) |
                ((byte)(value8) == 0 ? FLAG_Z : 0) |
                ((BitOperations.PopCount((uint)(byte)(value8)) & 1) == 0 ? FLAG_PV : 0) |
                (FLAG_H));
            return 0;
        }

        private static int _ASM_XOR(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            int form = instruction.Form & 31;
            int indexPair = (instruction.Form & 32) != 0 ? IX : (instruction.Form & 64) != 0 ? IY : HL;
            byte operand;
            if (form == 1)
                operand = (byte)instruction.Reg0;
            else
            {
                int sourceReg = (int)(instruction.Reg0);
                byte source;
                ushort sourceAddress = 0;
                switch (sourceReg)
                {
                    case 0:
                        source = cpu.GPr[BC].u8H;
                        break;
                    case 1:
                        source = cpu.GPr[BC].u8;
                        break;
                    case 2:
                        source = cpu.GPr[DE].u8H;
                        break;
                    case 3:
                        source = cpu.GPr[DE].u8;
                        break;
                    case 4:
                        source = cpu.GPr[indexPair].u8H;
                        break;
                    case 5:
                        source = cpu.GPr[indexPair].u8;
                        break;
                    case 6:
                        sourceAddress = unchecked((ushort)(cpu.GPr[indexPair].u16 + (sbyte)(instruction.Reg1)));
                        if (indexPair != HL)
                            cpu.instructionClocks += 5;
                        cpu.instructionClocks += 3;
                        int status = cpu.tlb.TLB_Read(sourceAddress, 8, out uint data);
                        if (status < 0)
                            return status;
                        source = (byte)data;
                        break;
                    default:
                        source = cpu.GPr[AF].u8H;
                        break;
                }
                operand = source;
            }
            int a8 = cpu.GPr[AF].u8H;
            int b8 = operand;
            byte value8 = (byte)(a8 ^ b8);
            cpu.GPr[AF].u8H = value8;
            cpu.GPr[AF].u8 = (byte)(((value8) & (FLAG_S | FLAG_Y | FLAG_X)) |
                ((byte)(value8) == 0 ? FLAG_Z : 0) |
                ((BitOperations.PopCount((uint)(byte)(value8)) & 1) == 0 ? FLAG_PV : 0) |
                (0));
            return 0;
        }

        private static int _ASM_OR(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            int form = instruction.Form & 31;
            int indexPair = (instruction.Form & 32) != 0 ? IX : (instruction.Form & 64) != 0 ? IY : HL;
            byte operand;
            if (form == 1)
                operand = (byte)instruction.Reg0;
            else
            {
                int sourceReg = (int)(instruction.Reg0);
                byte source;
                ushort sourceAddress = 0;
                switch (sourceReg)
                {
                    case 0:
                        source = cpu.GPr[BC].u8H;
                        break;
                    case 1:
                        source = cpu.GPr[BC].u8;
                        break;
                    case 2:
                        source = cpu.GPr[DE].u8H;
                        break;
                    case 3:
                        source = cpu.GPr[DE].u8;
                        break;
                    case 4:
                        source = cpu.GPr[indexPair].u8H;
                        break;
                    case 5:
                        source = cpu.GPr[indexPair].u8;
                        break;
                    case 6:
                        sourceAddress = unchecked((ushort)(cpu.GPr[indexPair].u16 + (sbyte)(instruction.Reg1)));
                        if (indexPair != HL)
                            cpu.instructionClocks += 5;
                        cpu.instructionClocks += 3;
                        int status = cpu.tlb.TLB_Read(sourceAddress, 8, out uint data);
                        if (status < 0)
                            return status;
                        source = (byte)data;
                        break;
                    default:
                        source = cpu.GPr[AF].u8H;
                        break;
                }
                operand = source;
            }
            int a8 = cpu.GPr[AF].u8H;
            int b8 = operand;
            byte value8 = (byte)(a8 | b8);
            cpu.GPr[AF].u8H = value8;
            cpu.GPr[AF].u8 = (byte)(((value8) & (FLAG_S | FLAG_Y | FLAG_X)) |
                ((byte)(value8) == 0 ? FLAG_Z : 0) |
                ((BitOperations.PopCount((uint)(byte)(value8)) & 1) == 0 ? FLAG_PV : 0) |
                (0));
            return 0;
        }

        private static int _ASM_CP(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            int form = instruction.Form & 31;
            int indexPair = (instruction.Form & 32) != 0 ? IX : (instruction.Form & 64) != 0 ? IY : HL;
            byte operand;
            if (form == 1)
                operand = (byte)instruction.Reg0;
            else
            {
                int sourceReg = (int)(instruction.Reg0);
                byte source;
                ushort sourceAddress = 0;
                switch (sourceReg)
                {
                    case 0:
                        source = cpu.GPr[BC].u8H;
                        break;
                    case 1:
                        source = cpu.GPr[BC].u8;
                        break;
                    case 2:
                        source = cpu.GPr[DE].u8H;
                        break;
                    case 3:
                        source = cpu.GPr[DE].u8;
                        break;
                    case 4:
                        source = cpu.GPr[indexPair].u8H;
                        break;
                    case 5:
                        source = cpu.GPr[indexPair].u8;
                        break;
                    case 6:
                        sourceAddress = unchecked((ushort)(cpu.GPr[indexPair].u16 + (sbyte)(instruction.Reg1)));
                        if (indexPair != HL)
                            cpu.instructionClocks += 5;
                        cpu.instructionClocks += 3;
                        int status = cpu.tlb.TLB_Read(sourceAddress, 8, out uint data);
                        if (status < 0)
                            return status;
                        source = (byte)data;
                        break;
                    default:
                        source = cpu.GPr[AF].u8H;
                        break;
                }
                operand = source;
            }
            int a8 = cpu.GPr[AF].u8H;
            int b8 = operand;
            int carry8 = 0;
            int result8 = a8 - b8 - carry8;
            byte value8 = (byte)result8;
            int flags8 = (value8 & FLAG_S) | (operand & (FLAG_Y | FLAG_X));
            if (value8 == 0)
                flags8 |= FLAG_Z;
            if (((a8 ^ b8 ^ result8) & 16) != 0)
                flags8 |= FLAG_H;
            if (((a8 ^ b8) & (a8 ^ result8) & 128) != 0)
                flags8 |= FLAG_PV;
            if (result8 < 0 || result8 > 255)
                flags8 |= FLAG_C;
            flags8 |= FLAG_N;
            cpu.GPr[AF].u8 = (byte)flags8;
            return 0;
        }

        private static int _ASM_RLC(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            int form = instruction.Form & 31;
            int indexPair = (instruction.Form & 32) != 0 ? IX : (instruction.Form & 64) != 0 ? IY : HL;
            bool indexed = indexPair != HL;
            if (indexed)
                cpu.instructionClocks += 3;
            else if (instruction.Reg0 == 6)
                cpu.instructionClocks++;
            int operand = indexed ? 6 : (int)instruction.Reg0;
            int oldReg = (int)(operand);
            byte old;
            ushort oldAddress = 0;
            switch (oldReg)
            {
                case 0:
                    old = cpu.GPr[BC].u8H;
                    break;
                case 1:
                    old = cpu.GPr[BC].u8;
                    break;
                case 2:
                    old = cpu.GPr[DE].u8H;
                    break;
                case 3:
                    old = cpu.GPr[DE].u8;
                    break;
                case 4:
                    old = cpu.GPr[indexPair].u8H;
                    break;
                case 5:
                    old = cpu.GPr[indexPair].u8;
                    break;
                case 6:
                    oldAddress = unchecked((ushort)(cpu.GPr[indexPair].u16 + (sbyte)(instruction.Reg2)));
                    cpu.instructionClocks += 3;
                    int status = cpu.tlb.TLB_Read(oldAddress, 8, out uint data);
                    if (status < 0)
                        return status;
                    old = (byte)data;
                    break;
                default:
                    old = cpu.GPr[AF].u8H;
                    break;
            }
            int carry = old >> 7;
            byte value = (byte)((old << 1) | carry);
            cpu.GPr[AF].u8 = (byte)(((value) & (FLAG_S | FLAG_Y | FLAG_X)) |
                ((byte)(value) == 0 ? FLAG_Z : 0) |
                ((BitOperations.PopCount((uint)(byte)(value)) & 1) == 0 ? FLAG_PV : 0) |
                (carry));
            switch (operand)
            {
                case 0:
                    cpu.GPr[BC].u8H = (byte)(value);
                    break;
                case 1:
                    cpu.GPr[BC].u8 = (byte)(value);
                    break;
                case 2:
                    cpu.GPr[DE].u8H = (byte)(value);
                    break;
                case 3:
                    cpu.GPr[DE].u8 = (byte)(value);
                    break;
                case 4:
                    cpu.GPr[indexPair].u8H = (byte)(value);
                    break;
                case 5:
                    cpu.GPr[indexPair].u8 = (byte)(value);
                    break;
                case 6:
                    cpu.instructionClocks += 3;
                    int status = cpu.tlb.TLB_Write(oldAddress, 8, (byte)(value));
                    if (status < 0)
                        return status;
                    break;
                default:
                    cpu.GPr[AF].u8H = (byte)(value);
                    break;
            }
            if (indexed && instruction.Reg0 != 6)
            {
                switch (instruction.Reg0)
                {
                    case 0:
                        cpu.GPr[BC].u8H = (byte)(value);
                        break;
                    case 1:
                        cpu.GPr[BC].u8 = (byte)(value);
                        break;
                    case 2:
                        cpu.GPr[DE].u8H = (byte)(value);
                        break;
                    case 3:
                        cpu.GPr[DE].u8 = (byte)(value);
                        break;
                    case 4:
                        cpu.GPr[HL].u8H = (byte)(value);
                        break;
                    case 5:
                        cpu.GPr[HL].u8 = (byte)(value);
                        break;
                    case 6:
                        cpu.instructionClocks += 3;
                        int status = cpu.tlb.TLB_Write(unchecked((ushort)(cpu.GPr[HL].u16 + (sbyte)(0))), 8, (byte)(value));
                        if (status < 0)
                            return status;
                        break;
                    default:
                        cpu.GPr[AF].u8H = (byte)(value);
                        break;
                }
            }
            return 0;
        }

        private static int _ASM_RRC(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            int form = instruction.Form & 31;
            int indexPair = (instruction.Form & 32) != 0 ? IX : (instruction.Form & 64) != 0 ? IY : HL;
            bool indexed = indexPair != HL;
            if (indexed)
                cpu.instructionClocks += 3;
            else if (instruction.Reg0 == 6)
                cpu.instructionClocks++;
            int operand = indexed ? 6 : (int)instruction.Reg0;
            int oldReg = (int)(operand);
            byte old;
            ushort oldAddress = 0;
            switch (oldReg)
            {
                case 0:
                    old = cpu.GPr[BC].u8H;
                    break;
                case 1:
                    old = cpu.GPr[BC].u8;
                    break;
                case 2:
                    old = cpu.GPr[DE].u8H;
                    break;
                case 3:
                    old = cpu.GPr[DE].u8;
                    break;
                case 4:
                    old = cpu.GPr[indexPair].u8H;
                    break;
                case 5:
                    old = cpu.GPr[indexPair].u8;
                    break;
                case 6:
                    oldAddress = unchecked((ushort)(cpu.GPr[indexPair].u16 + (sbyte)(instruction.Reg2)));
                    cpu.instructionClocks += 3;
                    int status = cpu.tlb.TLB_Read(oldAddress, 8, out uint data);
                    if (status < 0)
                        return status;
                    old = (byte)data;
                    break;
                default:
                    old = cpu.GPr[AF].u8H;
                    break;
            }
            int carry = old & 1;
            byte value = (byte)((old >> 1) | (carry << 7));
            cpu.GPr[AF].u8 = (byte)(((value) & (FLAG_S | FLAG_Y | FLAG_X)) |
                ((byte)(value) == 0 ? FLAG_Z : 0) |
                ((BitOperations.PopCount((uint)(byte)(value)) & 1) == 0 ? FLAG_PV : 0) |
                (carry));
            switch (operand)
            {
                case 0:
                    cpu.GPr[BC].u8H = (byte)(value);
                    break;
                case 1:
                    cpu.GPr[BC].u8 = (byte)(value);
                    break;
                case 2:
                    cpu.GPr[DE].u8H = (byte)(value);
                    break;
                case 3:
                    cpu.GPr[DE].u8 = (byte)(value);
                    break;
                case 4:
                    cpu.GPr[indexPair].u8H = (byte)(value);
                    break;
                case 5:
                    cpu.GPr[indexPair].u8 = (byte)(value);
                    break;
                case 6:
                    cpu.instructionClocks += 3;
                    int status = cpu.tlb.TLB_Write(oldAddress, 8, (byte)(value));
                    if (status < 0)
                        return status;
                    break;
                default:
                    cpu.GPr[AF].u8H = (byte)(value);
                    break;
            }
            if (indexed && instruction.Reg0 != 6)
            {
                switch (instruction.Reg0)
                {
                    case 0:
                        cpu.GPr[BC].u8H = (byte)(value);
                        break;
                    case 1:
                        cpu.GPr[BC].u8 = (byte)(value);
                        break;
                    case 2:
                        cpu.GPr[DE].u8H = (byte)(value);
                        break;
                    case 3:
                        cpu.GPr[DE].u8 = (byte)(value);
                        break;
                    case 4:
                        cpu.GPr[HL].u8H = (byte)(value);
                        break;
                    case 5:
                        cpu.GPr[HL].u8 = (byte)(value);
                        break;
                    case 6:
                        cpu.instructionClocks += 3;
                        int status = cpu.tlb.TLB_Write(unchecked((ushort)(cpu.GPr[HL].u16 + (sbyte)(0))), 8, (byte)(value));
                        if (status < 0)
                            return status;
                        break;
                    default:
                        cpu.GPr[AF].u8H = (byte)(value);
                        break;
                }
            }
            return 0;
        }

        private static int _ASM_RL(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            int form = instruction.Form & 31;
            int indexPair = (instruction.Form & 32) != 0 ? IX : (instruction.Form & 64) != 0 ? IY : HL;
            bool indexed = indexPair != HL;
            if (indexed)
                cpu.instructionClocks += 3;
            else if (instruction.Reg0 == 6)
                cpu.instructionClocks++;
            int operand = indexed ? 6 : (int)instruction.Reg0;
            int oldReg = (int)(operand);
            byte old;
            ushort oldAddress = 0;
            switch (oldReg)
            {
                case 0:
                    old = cpu.GPr[BC].u8H;
                    break;
                case 1:
                    old = cpu.GPr[BC].u8;
                    break;
                case 2:
                    old = cpu.GPr[DE].u8H;
                    break;
                case 3:
                    old = cpu.GPr[DE].u8;
                    break;
                case 4:
                    old = cpu.GPr[indexPair].u8H;
                    break;
                case 5:
                    old = cpu.GPr[indexPair].u8;
                    break;
                case 6:
                    oldAddress = unchecked((ushort)(cpu.GPr[indexPair].u16 + (sbyte)(instruction.Reg2)));
                    cpu.instructionClocks += 3;
                    int status = cpu.tlb.TLB_Read(oldAddress, 8, out uint data);
                    if (status < 0)
                        return status;
                    old = (byte)data;
                    break;
                default:
                    old = cpu.GPr[AF].u8H;
                    break;
            }
            int carry = old >> 7;
            byte value = (byte)((old << 1) | (cpu.GPr[AF].u8 & FLAG_C));
            cpu.GPr[AF].u8 = (byte)(((value) & (FLAG_S | FLAG_Y | FLAG_X)) |
                ((byte)(value) == 0 ? FLAG_Z : 0) |
                ((BitOperations.PopCount((uint)(byte)(value)) & 1) == 0 ? FLAG_PV : 0) |
                (carry));
            switch (operand)
            {
                case 0:
                    cpu.GPr[BC].u8H = (byte)(value);
                    break;
                case 1:
                    cpu.GPr[BC].u8 = (byte)(value);
                    break;
                case 2:
                    cpu.GPr[DE].u8H = (byte)(value);
                    break;
                case 3:
                    cpu.GPr[DE].u8 = (byte)(value);
                    break;
                case 4:
                    cpu.GPr[indexPair].u8H = (byte)(value);
                    break;
                case 5:
                    cpu.GPr[indexPair].u8 = (byte)(value);
                    break;
                case 6:
                    cpu.instructionClocks += 3;
                    int status = cpu.tlb.TLB_Write(oldAddress, 8, (byte)(value));
                    if (status < 0)
                        return status;
                    break;
                default:
                    cpu.GPr[AF].u8H = (byte)(value);
                    break;
            }
            if (indexed && instruction.Reg0 != 6)
            {
                switch (instruction.Reg0)
                {
                    case 0:
                        cpu.GPr[BC].u8H = (byte)(value);
                        break;
                    case 1:
                        cpu.GPr[BC].u8 = (byte)(value);
                        break;
                    case 2:
                        cpu.GPr[DE].u8H = (byte)(value);
                        break;
                    case 3:
                        cpu.GPr[DE].u8 = (byte)(value);
                        break;
                    case 4:
                        cpu.GPr[HL].u8H = (byte)(value);
                        break;
                    case 5:
                        cpu.GPr[HL].u8 = (byte)(value);
                        break;
                    case 6:
                        cpu.instructionClocks += 3;
                        int status = cpu.tlb.TLB_Write(unchecked((ushort)(cpu.GPr[HL].u16 + (sbyte)(0))), 8, (byte)(value));
                        if (status < 0)
                            return status;
                        break;
                    default:
                        cpu.GPr[AF].u8H = (byte)(value);
                        break;
                }
            }
            return 0;
        }

        private static int _ASM_RR(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            int form = instruction.Form & 31;
            int indexPair = (instruction.Form & 32) != 0 ? IX : (instruction.Form & 64) != 0 ? IY : HL;
            bool indexed = indexPair != HL;
            if (indexed)
                cpu.instructionClocks += 3;
            else if (instruction.Reg0 == 6)
                cpu.instructionClocks++;
            int operand = indexed ? 6 : (int)instruction.Reg0;
            int oldReg = (int)(operand);
            byte old;
            ushort oldAddress = 0;
            switch (oldReg)
            {
                case 0:
                    old = cpu.GPr[BC].u8H;
                    break;
                case 1:
                    old = cpu.GPr[BC].u8;
                    break;
                case 2:
                    old = cpu.GPr[DE].u8H;
                    break;
                case 3:
                    old = cpu.GPr[DE].u8;
                    break;
                case 4:
                    old = cpu.GPr[indexPair].u8H;
                    break;
                case 5:
                    old = cpu.GPr[indexPair].u8;
                    break;
                case 6:
                    oldAddress = unchecked((ushort)(cpu.GPr[indexPair].u16 + (sbyte)(instruction.Reg2)));
                    cpu.instructionClocks += 3;
                    int status = cpu.tlb.TLB_Read(oldAddress, 8, out uint data);
                    if (status < 0)
                        return status;
                    old = (byte)data;
                    break;
                default:
                    old = cpu.GPr[AF].u8H;
                    break;
            }
            int carry = old & 1;
            byte value = (byte)((old >> 1) | ((cpu.GPr[AF].u8 & FLAG_C) << 7));
            cpu.GPr[AF].u8 = (byte)(((value) & (FLAG_S | FLAG_Y | FLAG_X)) |
                ((byte)(value) == 0 ? FLAG_Z : 0) |
                ((BitOperations.PopCount((uint)(byte)(value)) & 1) == 0 ? FLAG_PV : 0) |
                (carry));
            switch (operand)
            {
                case 0:
                    cpu.GPr[BC].u8H = (byte)(value);
                    break;
                case 1:
                    cpu.GPr[BC].u8 = (byte)(value);
                    break;
                case 2:
                    cpu.GPr[DE].u8H = (byte)(value);
                    break;
                case 3:
                    cpu.GPr[DE].u8 = (byte)(value);
                    break;
                case 4:
                    cpu.GPr[indexPair].u8H = (byte)(value);
                    break;
                case 5:
                    cpu.GPr[indexPair].u8 = (byte)(value);
                    break;
                case 6:
                    cpu.instructionClocks += 3;
                    int status = cpu.tlb.TLB_Write(oldAddress, 8, (byte)(value));
                    if (status < 0)
                        return status;
                    break;
                default:
                    cpu.GPr[AF].u8H = (byte)(value);
                    break;
            }
            if (indexed && instruction.Reg0 != 6)
            {
                switch (instruction.Reg0)
                {
                    case 0:
                        cpu.GPr[BC].u8H = (byte)(value);
                        break;
                    case 1:
                        cpu.GPr[BC].u8 = (byte)(value);
                        break;
                    case 2:
                        cpu.GPr[DE].u8H = (byte)(value);
                        break;
                    case 3:
                        cpu.GPr[DE].u8 = (byte)(value);
                        break;
                    case 4:
                        cpu.GPr[HL].u8H = (byte)(value);
                        break;
                    case 5:
                        cpu.GPr[HL].u8 = (byte)(value);
                        break;
                    case 6:
                        cpu.instructionClocks += 3;
                        int status = cpu.tlb.TLB_Write(unchecked((ushort)(cpu.GPr[HL].u16 + (sbyte)(0))), 8, (byte)(value));
                        if (status < 0)
                            return status;
                        break;
                    default:
                        cpu.GPr[AF].u8H = (byte)(value);
                        break;
                }
            }
            return 0;
        }

        private static int _ASM_SLA(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            int form = instruction.Form & 31;
            int indexPair = (instruction.Form & 32) != 0 ? IX : (instruction.Form & 64) != 0 ? IY : HL;
            bool indexed = indexPair != HL;
            if (indexed)
                cpu.instructionClocks += 3;
            else if (instruction.Reg0 == 6)
                cpu.instructionClocks++;
            int operand = indexed ? 6 : (int)instruction.Reg0;
            int oldReg = (int)(operand);
            byte old;
            ushort oldAddress = 0;
            switch (oldReg)
            {
                case 0:
                    old = cpu.GPr[BC].u8H;
                    break;
                case 1:
                    old = cpu.GPr[BC].u8;
                    break;
                case 2:
                    old = cpu.GPr[DE].u8H;
                    break;
                case 3:
                    old = cpu.GPr[DE].u8;
                    break;
                case 4:
                    old = cpu.GPr[indexPair].u8H;
                    break;
                case 5:
                    old = cpu.GPr[indexPair].u8;
                    break;
                case 6:
                    oldAddress = unchecked((ushort)(cpu.GPr[indexPair].u16 + (sbyte)(instruction.Reg2)));
                    cpu.instructionClocks += 3;
                    int status = cpu.tlb.TLB_Read(oldAddress, 8, out uint data);
                    if (status < 0)
                        return status;
                    old = (byte)data;
                    break;
                default:
                    old = cpu.GPr[AF].u8H;
                    break;
            }
            int carry = old >> 7;
            byte value = (byte)(old << 1);
            cpu.GPr[AF].u8 = (byte)(((value) & (FLAG_S | FLAG_Y | FLAG_X)) |
                ((byte)(value) == 0 ? FLAG_Z : 0) |
                ((BitOperations.PopCount((uint)(byte)(value)) & 1) == 0 ? FLAG_PV : 0) |
                (carry));
            switch (operand)
            {
                case 0:
                    cpu.GPr[BC].u8H = (byte)(value);
                    break;
                case 1:
                    cpu.GPr[BC].u8 = (byte)(value);
                    break;
                case 2:
                    cpu.GPr[DE].u8H = (byte)(value);
                    break;
                case 3:
                    cpu.GPr[DE].u8 = (byte)(value);
                    break;
                case 4:
                    cpu.GPr[indexPair].u8H = (byte)(value);
                    break;
                case 5:
                    cpu.GPr[indexPair].u8 = (byte)(value);
                    break;
                case 6:
                    cpu.instructionClocks += 3;
                    int status = cpu.tlb.TLB_Write(oldAddress, 8, (byte)(value));
                    if (status < 0)
                        return status;
                    break;
                default:
                    cpu.GPr[AF].u8H = (byte)(value);
                    break;
            }
            if (indexed && instruction.Reg0 != 6)
            {
                switch (instruction.Reg0)
                {
                    case 0:
                        cpu.GPr[BC].u8H = (byte)(value);
                        break;
                    case 1:
                        cpu.GPr[BC].u8 = (byte)(value);
                        break;
                    case 2:
                        cpu.GPr[DE].u8H = (byte)(value);
                        break;
                    case 3:
                        cpu.GPr[DE].u8 = (byte)(value);
                        break;
                    case 4:
                        cpu.GPr[HL].u8H = (byte)(value);
                        break;
                    case 5:
                        cpu.GPr[HL].u8 = (byte)(value);
                        break;
                    case 6:
                        cpu.instructionClocks += 3;
                        int status = cpu.tlb.TLB_Write(unchecked((ushort)(cpu.GPr[HL].u16 + (sbyte)(0))), 8, (byte)(value));
                        if (status < 0)
                            return status;
                        break;
                    default:
                        cpu.GPr[AF].u8H = (byte)(value);
                        break;
                }
            }
            return 0;
        }

        private static int _ASM_SRA(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            int form = instruction.Form & 31;
            int indexPair = (instruction.Form & 32) != 0 ? IX : (instruction.Form & 64) != 0 ? IY : HL;
            bool indexed = indexPair != HL;
            if (indexed)
                cpu.instructionClocks += 3;
            else if (instruction.Reg0 == 6)
                cpu.instructionClocks++;
            int operand = indexed ? 6 : (int)instruction.Reg0;
            int oldReg = (int)(operand);
            byte old;
            ushort oldAddress = 0;
            switch (oldReg)
            {
                case 0:
                    old = cpu.GPr[BC].u8H;
                    break;
                case 1:
                    old = cpu.GPr[BC].u8;
                    break;
                case 2:
                    old = cpu.GPr[DE].u8H;
                    break;
                case 3:
                    old = cpu.GPr[DE].u8;
                    break;
                case 4:
                    old = cpu.GPr[indexPair].u8H;
                    break;
                case 5:
                    old = cpu.GPr[indexPair].u8;
                    break;
                case 6:
                    oldAddress = unchecked((ushort)(cpu.GPr[indexPair].u16 + (sbyte)(instruction.Reg2)));
                    cpu.instructionClocks += 3;
                    int status = cpu.tlb.TLB_Read(oldAddress, 8, out uint data);
                    if (status < 0)
                        return status;
                    old = (byte)data;
                    break;
                default:
                    old = cpu.GPr[AF].u8H;
                    break;
            }
            int carry = old & 1;
            byte value = (byte)((old >> 1) | (old & 128));
            cpu.GPr[AF].u8 = (byte)(((value) & (FLAG_S | FLAG_Y | FLAG_X)) |
                ((byte)(value) == 0 ? FLAG_Z : 0) |
                ((BitOperations.PopCount((uint)(byte)(value)) & 1) == 0 ? FLAG_PV : 0) |
                (carry));
            switch (operand)
            {
                case 0:
                    cpu.GPr[BC].u8H = (byte)(value);
                    break;
                case 1:
                    cpu.GPr[BC].u8 = (byte)(value);
                    break;
                case 2:
                    cpu.GPr[DE].u8H = (byte)(value);
                    break;
                case 3:
                    cpu.GPr[DE].u8 = (byte)(value);
                    break;
                case 4:
                    cpu.GPr[indexPair].u8H = (byte)(value);
                    break;
                case 5:
                    cpu.GPr[indexPair].u8 = (byte)(value);
                    break;
                case 6:
                    cpu.instructionClocks += 3;
                    int status = cpu.tlb.TLB_Write(oldAddress, 8, (byte)(value));
                    if (status < 0)
                        return status;
                    break;
                default:
                    cpu.GPr[AF].u8H = (byte)(value);
                    break;
            }
            if (indexed && instruction.Reg0 != 6)
            {
                switch (instruction.Reg0)
                {
                    case 0:
                        cpu.GPr[BC].u8H = (byte)(value);
                        break;
                    case 1:
                        cpu.GPr[BC].u8 = (byte)(value);
                        break;
                    case 2:
                        cpu.GPr[DE].u8H = (byte)(value);
                        break;
                    case 3:
                        cpu.GPr[DE].u8 = (byte)(value);
                        break;
                    case 4:
                        cpu.GPr[HL].u8H = (byte)(value);
                        break;
                    case 5:
                        cpu.GPr[HL].u8 = (byte)(value);
                        break;
                    case 6:
                        cpu.instructionClocks += 3;
                        int status = cpu.tlb.TLB_Write(unchecked((ushort)(cpu.GPr[HL].u16 + (sbyte)(0))), 8, (byte)(value));
                        if (status < 0)
                            return status;
                        break;
                    default:
                        cpu.GPr[AF].u8H = (byte)(value);
                        break;
                }
            }
            return 0;
        }

        private static int _ASM_SLL(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            int form = instruction.Form & 31;
            int indexPair = (instruction.Form & 32) != 0 ? IX : (instruction.Form & 64) != 0 ? IY : HL;
            bool indexed = indexPair != HL;
            if (indexed)
                cpu.instructionClocks += 3;
            else if (instruction.Reg0 == 6)
                cpu.instructionClocks++;
            int operand = indexed ? 6 : (int)instruction.Reg0;
            int oldReg = (int)(operand);
            byte old;
            ushort oldAddress = 0;
            switch (oldReg)
            {
                case 0:
                    old = cpu.GPr[BC].u8H;
                    break;
                case 1:
                    old = cpu.GPr[BC].u8;
                    break;
                case 2:
                    old = cpu.GPr[DE].u8H;
                    break;
                case 3:
                    old = cpu.GPr[DE].u8;
                    break;
                case 4:
                    old = cpu.GPr[indexPair].u8H;
                    break;
                case 5:
                    old = cpu.GPr[indexPair].u8;
                    break;
                case 6:
                    oldAddress = unchecked((ushort)(cpu.GPr[indexPair].u16 + (sbyte)(instruction.Reg2)));
                    cpu.instructionClocks += 3;
                    int status = cpu.tlb.TLB_Read(oldAddress, 8, out uint data);
                    if (status < 0)
                        return status;
                    old = (byte)data;
                    break;
                default:
                    old = cpu.GPr[AF].u8H;
                    break;
            }
            int carry = old >> 7;
            byte value = (byte)((old << 1) | 1);
            cpu.GPr[AF].u8 = (byte)(((value) & (FLAG_S | FLAG_Y | FLAG_X)) |
                ((byte)(value) == 0 ? FLAG_Z : 0) |
                ((BitOperations.PopCount((uint)(byte)(value)) & 1) == 0 ? FLAG_PV : 0) |
                (carry));
            switch (operand)
            {
                case 0:
                    cpu.GPr[BC].u8H = (byte)(value);
                    break;
                case 1:
                    cpu.GPr[BC].u8 = (byte)(value);
                    break;
                case 2:
                    cpu.GPr[DE].u8H = (byte)(value);
                    break;
                case 3:
                    cpu.GPr[DE].u8 = (byte)(value);
                    break;
                case 4:
                    cpu.GPr[indexPair].u8H = (byte)(value);
                    break;
                case 5:
                    cpu.GPr[indexPair].u8 = (byte)(value);
                    break;
                case 6:
                    cpu.instructionClocks += 3;
                    int status = cpu.tlb.TLB_Write(oldAddress, 8, (byte)(value));
                    if (status < 0)
                        return status;
                    break;
                default:
                    cpu.GPr[AF].u8H = (byte)(value);
                    break;
            }
            if (indexed && instruction.Reg0 != 6)
            {
                switch (instruction.Reg0)
                {
                    case 0:
                        cpu.GPr[BC].u8H = (byte)(value);
                        break;
                    case 1:
                        cpu.GPr[BC].u8 = (byte)(value);
                        break;
                    case 2:
                        cpu.GPr[DE].u8H = (byte)(value);
                        break;
                    case 3:
                        cpu.GPr[DE].u8 = (byte)(value);
                        break;
                    case 4:
                        cpu.GPr[HL].u8H = (byte)(value);
                        break;
                    case 5:
                        cpu.GPr[HL].u8 = (byte)(value);
                        break;
                    case 6:
                        cpu.instructionClocks += 3;
                        int status = cpu.tlb.TLB_Write(unchecked((ushort)(cpu.GPr[HL].u16 + (sbyte)(0))), 8, (byte)(value));
                        if (status < 0)
                            return status;
                        break;
                    default:
                        cpu.GPr[AF].u8H = (byte)(value);
                        break;
                }
            }
            return 0;
        }

        private static int _ASM_SRL(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            int form = instruction.Form & 31;
            int indexPair = (instruction.Form & 32) != 0 ? IX : (instruction.Form & 64) != 0 ? IY : HL;
            bool indexed = indexPair != HL;
            if (indexed)
                cpu.instructionClocks += 3;
            else if (instruction.Reg0 == 6)
                cpu.instructionClocks++;
            int operand = indexed ? 6 : (int)instruction.Reg0;
            int oldReg = (int)(operand);
            byte old;
            ushort oldAddress = 0;
            switch (oldReg)
            {
                case 0:
                    old = cpu.GPr[BC].u8H;
                    break;
                case 1:
                    old = cpu.GPr[BC].u8;
                    break;
                case 2:
                    old = cpu.GPr[DE].u8H;
                    break;
                case 3:
                    old = cpu.GPr[DE].u8;
                    break;
                case 4:
                    old = cpu.GPr[indexPair].u8H;
                    break;
                case 5:
                    old = cpu.GPr[indexPair].u8;
                    break;
                case 6:
                    oldAddress = unchecked((ushort)(cpu.GPr[indexPair].u16 + (sbyte)(instruction.Reg2)));
                    cpu.instructionClocks += 3;
                    int status = cpu.tlb.TLB_Read(oldAddress, 8, out uint data);
                    if (status < 0)
                        return status;
                    old = (byte)data;
                    break;
                default:
                    old = cpu.GPr[AF].u8H;
                    break;
            }
            int carry = old & 1;
            byte value = (byte)(old >> 1);
            cpu.GPr[AF].u8 = (byte)(((value) & (FLAG_S | FLAG_Y | FLAG_X)) |
                ((byte)(value) == 0 ? FLAG_Z : 0) |
                ((BitOperations.PopCount((uint)(byte)(value)) & 1) == 0 ? FLAG_PV : 0) |
                (carry));
            switch (operand)
            {
                case 0:
                    cpu.GPr[BC].u8H = (byte)(value);
                    break;
                case 1:
                    cpu.GPr[BC].u8 = (byte)(value);
                    break;
                case 2:
                    cpu.GPr[DE].u8H = (byte)(value);
                    break;
                case 3:
                    cpu.GPr[DE].u8 = (byte)(value);
                    break;
                case 4:
                    cpu.GPr[indexPair].u8H = (byte)(value);
                    break;
                case 5:
                    cpu.GPr[indexPair].u8 = (byte)(value);
                    break;
                case 6:
                    cpu.instructionClocks += 3;
                    int status = cpu.tlb.TLB_Write(oldAddress, 8, (byte)(value));
                    if (status < 0)
                        return status;
                    break;
                default:
                    cpu.GPr[AF].u8H = (byte)(value);
                    break;
            }
            if (indexed && instruction.Reg0 != 6)
            {
                switch (instruction.Reg0)
                {
                    case 0:
                        cpu.GPr[BC].u8H = (byte)(value);
                        break;
                    case 1:
                        cpu.GPr[BC].u8 = (byte)(value);
                        break;
                    case 2:
                        cpu.GPr[DE].u8H = (byte)(value);
                        break;
                    case 3:
                        cpu.GPr[DE].u8 = (byte)(value);
                        break;
                    case 4:
                        cpu.GPr[HL].u8H = (byte)(value);
                        break;
                    case 5:
                        cpu.GPr[HL].u8 = (byte)(value);
                        break;
                    case 6:
                        cpu.instructionClocks += 3;
                        int status = cpu.tlb.TLB_Write(unchecked((ushort)(cpu.GPr[HL].u16 + (sbyte)(0))), 8, (byte)(value));
                        if (status < 0)
                            return status;
                        break;
                    default:
                        cpu.GPr[AF].u8H = (byte)(value);
                        break;
                }
            }
            return 0;
        }

        private static int _ASM_BIT(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            int form = instruction.Form & 31;
            int indexPair = (instruction.Form & 32) != 0 ? IX : (instruction.Form & 64) != 0 ? IY : HL;
            bool indexed = indexPair != HL;
            if (indexed)
                cpu.instructionClocks += 3;
            else if (instruction.Reg0 == 6)
                cpu.instructionClocks++;
            int operand = indexed ? 6 : (int)instruction.Reg0;
            int oldReg = (int)(operand);
            byte old;
            ushort oldAddress = 0;
            switch (oldReg)
            {
                case 0:
                    old = cpu.GPr[BC].u8H;
                    break;
                case 1:
                    old = cpu.GPr[BC].u8;
                    break;
                case 2:
                    old = cpu.GPr[DE].u8H;
                    break;
                case 3:
                    old = cpu.GPr[DE].u8;
                    break;
                case 4:
                    old = cpu.GPr[indexPair].u8H;
                    break;
                case 5:
                    old = cpu.GPr[indexPair].u8;
                    break;
                case 6:
                    oldAddress = unchecked((ushort)(cpu.GPr[indexPair].u16 + (sbyte)(instruction.Reg2)));
                    cpu.instructionClocks += 3;
                    int status = cpu.tlb.TLB_Read(oldAddress, 8, out uint data);
                    if (status < 0)
                        return status;
                    old = (byte)data;
                    break;
                default:
                    old = cpu.GPr[AF].u8H;
                    break;
            }
            int bit = (int)instruction.Reg1;
            bool zero = (old & (1 << bit)) == 0;
            int xy = indexed ? oldAddress >> 8 : old;
            cpu.GPr[AF].u8 = (byte)((cpu.GPr[AF].u8 & FLAG_C) | FLAG_H |
                (xy & (FLAG_Y | FLAG_X)) |
                (zero ? FLAG_Z | FLAG_PV : 0) |
                (bit == 7 && !zero ? FLAG_S : 0));
            return 0;
        }

        private static int _ASM_RES(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            int form = instruction.Form & 31;
            int indexPair = (instruction.Form & 32) != 0 ? IX : (instruction.Form & 64) != 0 ? IY : HL;
            bool indexed = indexPair != HL;
            if (indexed)
                cpu.instructionClocks += 3;
            else if (instruction.Reg0 == 6)
                cpu.instructionClocks++;
            int operand = indexed ? 6 : (int)instruction.Reg0;
            int oldReg = (int)(operand);
            byte old;
            ushort oldAddress = 0;
            switch (oldReg)
            {
                case 0:
                    old = cpu.GPr[BC].u8H;
                    break;
                case 1:
                    old = cpu.GPr[BC].u8;
                    break;
                case 2:
                    old = cpu.GPr[DE].u8H;
                    break;
                case 3:
                    old = cpu.GPr[DE].u8;
                    break;
                case 4:
                    old = cpu.GPr[indexPair].u8H;
                    break;
                case 5:
                    old = cpu.GPr[indexPair].u8;
                    break;
                case 6:
                    oldAddress = unchecked((ushort)(cpu.GPr[indexPair].u16 + (sbyte)(instruction.Reg2)));
                    cpu.instructionClocks += 3;
                    int status = cpu.tlb.TLB_Read(oldAddress, 8, out uint data);
                    if (status < 0)
                        return status;
                    old = (byte)data;
                    break;
                default:
                    old = cpu.GPr[AF].u8H;
                    break;
            }
            byte value = (byte)(old & ~ (1 << (int)instruction.Reg1));
            switch (operand)
            {
                case 0:
                    cpu.GPr[BC].u8H = (byte)(value);
                    break;
                case 1:
                    cpu.GPr[BC].u8 = (byte)(value);
                    break;
                case 2:
                    cpu.GPr[DE].u8H = (byte)(value);
                    break;
                case 3:
                    cpu.GPr[DE].u8 = (byte)(value);
                    break;
                case 4:
                    cpu.GPr[indexPair].u8H = (byte)(value);
                    break;
                case 5:
                    cpu.GPr[indexPair].u8 = (byte)(value);
                    break;
                case 6:
                    cpu.instructionClocks += 3;
                    int status = cpu.tlb.TLB_Write(oldAddress, 8, (byte)(value));
                    if (status < 0)
                        return status;
                    break;
                default:
                    cpu.GPr[AF].u8H = (byte)(value);
                    break;
            }
            if (indexed && instruction.Reg0 != 6)
            {
                switch (instruction.Reg0)
                {
                    case 0:
                        cpu.GPr[BC].u8H = (byte)(value);
                        break;
                    case 1:
                        cpu.GPr[BC].u8 = (byte)(value);
                        break;
                    case 2:
                        cpu.GPr[DE].u8H = (byte)(value);
                        break;
                    case 3:
                        cpu.GPr[DE].u8 = (byte)(value);
                        break;
                    case 4:
                        cpu.GPr[HL].u8H = (byte)(value);
                        break;
                    case 5:
                        cpu.GPr[HL].u8 = (byte)(value);
                        break;
                    case 6:
                        cpu.instructionClocks += 3;
                        int status = cpu.tlb.TLB_Write(unchecked((ushort)(cpu.GPr[HL].u16 + (sbyte)(0))), 8, (byte)(value));
                        if (status < 0)
                            return status;
                        break;
                    default:
                        cpu.GPr[AF].u8H = (byte)(value);
                        break;
                }
            }
            return 0;
        }

        private static int _ASM_SET(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            int form = instruction.Form & 31;
            int indexPair = (instruction.Form & 32) != 0 ? IX : (instruction.Form & 64) != 0 ? IY : HL;
            bool indexed = indexPair != HL;
            if (indexed)
                cpu.instructionClocks += 3;
            else if (instruction.Reg0 == 6)
                cpu.instructionClocks++;
            int operand = indexed ? 6 : (int)instruction.Reg0;
            int oldReg = (int)(operand);
            byte old;
            ushort oldAddress = 0;
            switch (oldReg)
            {
                case 0:
                    old = cpu.GPr[BC].u8H;
                    break;
                case 1:
                    old = cpu.GPr[BC].u8;
                    break;
                case 2:
                    old = cpu.GPr[DE].u8H;
                    break;
                case 3:
                    old = cpu.GPr[DE].u8;
                    break;
                case 4:
                    old = cpu.GPr[indexPair].u8H;
                    break;
                case 5:
                    old = cpu.GPr[indexPair].u8;
                    break;
                case 6:
                    oldAddress = unchecked((ushort)(cpu.GPr[indexPair].u16 + (sbyte)(instruction.Reg2)));
                    cpu.instructionClocks += 3;
                    int status = cpu.tlb.TLB_Read(oldAddress, 8, out uint data);
                    if (status < 0)
                        return status;
                    old = (byte)data;
                    break;
                default:
                    old = cpu.GPr[AF].u8H;
                    break;
            }
            byte value = (byte)(old | (1 << (int)instruction.Reg1));
            switch (operand)
            {
                case 0:
                    cpu.GPr[BC].u8H = (byte)(value);
                    break;
                case 1:
                    cpu.GPr[BC].u8 = (byte)(value);
                    break;
                case 2:
                    cpu.GPr[DE].u8H = (byte)(value);
                    break;
                case 3:
                    cpu.GPr[DE].u8 = (byte)(value);
                    break;
                case 4:
                    cpu.GPr[indexPair].u8H = (byte)(value);
                    break;
                case 5:
                    cpu.GPr[indexPair].u8 = (byte)(value);
                    break;
                case 6:
                    cpu.instructionClocks += 3;
                    int status = cpu.tlb.TLB_Write(oldAddress, 8, (byte)(value));
                    if (status < 0)
                        return status;
                    break;
                default:
                    cpu.GPr[AF].u8H = (byte)(value);
                    break;
            }
            if (indexed && instruction.Reg0 != 6)
            {
                switch (instruction.Reg0)
                {
                    case 0:
                        cpu.GPr[BC].u8H = (byte)(value);
                        break;
                    case 1:
                        cpu.GPr[BC].u8 = (byte)(value);
                        break;
                    case 2:
                        cpu.GPr[DE].u8H = (byte)(value);
                        break;
                    case 3:
                        cpu.GPr[DE].u8 = (byte)(value);
                        break;
                    case 4:
                        cpu.GPr[HL].u8H = (byte)(value);
                        break;
                    case 5:
                        cpu.GPr[HL].u8 = (byte)(value);
                        break;
                    case 6:
                        cpu.instructionClocks += 3;
                        int status = cpu.tlb.TLB_Write(unchecked((ushort)(cpu.GPr[HL].u16 + (sbyte)(0))), 8, (byte)(value));
                        if (status < 0)
                            return status;
                        break;
                    default:
                        cpu.GPr[AF].u8H = (byte)(value);
                        break;
                }
            }
            return 0;
        }

        private static int _ASM_RLCA(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            byte old = cpu.GPr[AF].u8H;
            int carry = old >> 7;
            byte value = (byte)((old << 1) | carry);
            cpu.GPr[AF].u8H = value;
            cpu.GPr[AF].u8 = (byte)((cpu.GPr[AF].u8 & (FLAG_S | FLAG_Z | FLAG_PV)) |
                (value & (FLAG_Y | FLAG_X)) | carry);
            return 0;
        }

        private static int _ASM_RRCA(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            byte old = cpu.GPr[AF].u8H;
            int carry = old & 1;
            byte value = (byte)((old >> 1) | (carry << 7));
            cpu.GPr[AF].u8H = value;
            cpu.GPr[AF].u8 = (byte)((cpu.GPr[AF].u8 & (FLAG_S | FLAG_Z | FLAG_PV)) |
                (value & (FLAG_Y | FLAG_X)) | carry);
            return 0;
        }

        private static int _ASM_RLA(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            byte old = cpu.GPr[AF].u8H;
            int carry = old >> 7;
            byte value = (byte)((old << 1) | (cpu.GPr[AF].u8 & FLAG_C));
            cpu.GPr[AF].u8H = value;
            cpu.GPr[AF].u8 = (byte)((cpu.GPr[AF].u8 & (FLAG_S | FLAG_Z | FLAG_PV)) |
                (value & (FLAG_Y | FLAG_X)) | carry);
            return 0;
        }

        private static int _ASM_RRA(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            byte old = cpu.GPr[AF].u8H;
            int carry = old & 1;
            byte value = (byte)((old >> 1) | ((cpu.GPr[AF].u8 & FLAG_C) << 7));
            cpu.GPr[AF].u8H = value;
            cpu.GPr[AF].u8 = (byte)((cpu.GPr[AF].u8 & (FLAG_S | FLAG_Z | FLAG_PV)) |
                (value & (FLAG_Y | FLAG_X)) | carry);
            return 0;
        }

        private static int _ASM_DAA(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            byte old = cpu.GPr[AF].u8H;
            byte flags = cpu.GPr[AF].u8;
            bool subtract = (flags & FLAG_N) != 0;
            bool carry = (flags & FLAG_C) != 0;
            int correction = 0;
            if ((flags & FLAG_H) != 0 || (!subtract && (old & 15) > 9))
                correction |= 6;
            if (carry || (!subtract && old > 0x99))
            {
                correction |= 0x60;
                carry = true;
            }
            byte value = (byte)(subtract ? old - correction : old + correction);
            cpu.GPr[AF].u8H = value;
            cpu.GPr[AF].u8 = (byte)(((value) & (FLAG_S | FLAG_Y | FLAG_X)) |
                ((byte)(value) == 0 ? FLAG_Z : 0) |
                ((BitOperations.PopCount((uint)(byte)(value)) & 1) == 0 ? FLAG_PV : 0) |
                ((flags & FLAG_N) | (carry ? FLAG_C : 0) | (((old ^ value) & 16) != 0 ? FLAG_H : 0)));
            return 0;
        }

        private static int _ASM_CPL(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            cpu.GPr[AF].u8H = (byte)~cpu.GPr[AF].u8H;
            cpu.GPr[AF].u8 = (byte)((cpu.GPr[AF].u8 & (FLAG_S | FLAG_Z | FLAG_PV | FLAG_C)) |
                (cpu.GPr[AF].u8H & (FLAG_Y | FLAG_X)) | FLAG_H | FLAG_N);
            return 0;
        }

        private static int _ASM_SCF(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            cpu.GPr[AF].u8 = (byte)((cpu.GPr[AF].u8 & (FLAG_S | FLAG_Z | FLAG_PV)) |
                (cpu.GPr[AF].u8H & (FLAG_Y | FLAG_X)) | FLAG_C);
            return 0;
        }

        private static int _ASM_CCF(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            int oldCarry = cpu.GPr[AF].u8 & FLAG_C;
            cpu.GPr[AF].u8 = (byte)((cpu.GPr[AF].u8 & (FLAG_S | FLAG_Z | FLAG_PV)) |
                (cpu.GPr[AF].u8H & (FLAG_Y | FLAG_X)) | (oldCarry != 0 ? FLAG_H : FLAG_C));
            return 0;
        }

        private static int _ASM_NEG(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            int old = cpu.GPr[AF].u8H;
            byte value = unchecked((byte)-old);
            cpu.GPr[AF].u8H = value;
            cpu.GPr[AF].u8 = (byte)((value & (FLAG_S | FLAG_Y | FLAG_X)) |
                (value == 0 ? FLAG_Z : 0) |
                ((old & 15) != 0 ? FLAG_H : 0) |
                (old == 128 ? FLAG_PV : 0) |
                (old != 0 ? FLAG_C : 0) | FLAG_N);
            return 0;
        }

        private static int _ASM_JR(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            int form = instruction.Form & 31;
            int indexPair = (instruction.Form & 32) != 0 ? IX : (instruction.Form & 64) != 0 ? IY : HL;
            if (form == 1)
            {
                byte f = cpu.GPr[AF].u8;
                bool condition = (instruction.Reg0) switch
                {
                    0 => (f & FLAG_Z) == 0,
                    1 => (f & FLAG_Z) != 0,
                    2 => (f & FLAG_C) == 0,
                    3 => (f & FLAG_C) != 0,
                    4 => (f & FLAG_PV) == 0,
                    5 => (f & FLAG_PV) != 0,
                    6 => (f & FLAG_S) == 0,
                    7 => (f & FLAG_S) != 0,
                    _ => false
                };
                if (!condition)
                    return 0;
            }
            cpu.instructionClocks += 5;
            cpu.runState->Address = unchecked((ushort)(cpu.runState->Address + (sbyte)(form == 1 ? instruction.Reg1 : instruction.Reg0)));
            return 0;
        }

        private static int _ASM_JP(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            int form = instruction.Form & 31;
            int indexPair = (instruction.Form & 32) != 0 ? IX : (instruction.Form & 64) != 0 ? IY : HL;
            if (form == 1)
            {
                byte f = cpu.GPr[AF].u8;
                bool condition = (instruction.Reg0) switch
                {
                    0 => (f & FLAG_Z) == 0,
                    1 => (f & FLAG_Z) != 0,
                    2 => (f & FLAG_C) == 0,
                    3 => (f & FLAG_C) != 0,
                    4 => (f & FLAG_PV) == 0,
                    5 => (f & FLAG_PV) != 0,
                    6 => (f & FLAG_S) == 0,
                    7 => (f & FLAG_S) != 0,
                    _ => false
                };
                if (!condition)
                    return 0;
            }
            cpu.runState->Address = form == 2 ? cpu.GPr[indexPair].u16 : (ushort)(form == 1 ? instruction.Reg1 : instruction.Reg0);
            return 0;
        }

        private static int _ASM_CALL(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            int form = instruction.Form & 31;
            int indexPair = (instruction.Form & 32) != 0 ? IX : (instruction.Form & 64) != 0 ? IY : HL;
            if (form == 1)
            {
                byte f = cpu.GPr[AF].u8;
                bool condition = (instruction.Reg0) switch
                {
                    0 => (f & FLAG_Z) == 0,
                    1 => (f & FLAG_Z) != 0,
                    2 => (f & FLAG_C) == 0,
                    3 => (f & FLAG_C) != 0,
                    4 => (f & FLAG_PV) == 0,
                    5 => (f & FLAG_PV) != 0,
                    6 => (f & FLAG_S) == 0,
                    7 => (f & FLAG_S) != 0,
                    _ => false
                };
                if (!condition)
                    return 0;
            }
            uint target = form == 1 ? instruction.Reg1 : instruction.Reg0;
            cpu.instructionClocks++;
            cpu.GPr[SP].u16--;
            cpu.instructionClocks += 3;
            int stackStatus = cpu.tlb.TLB_Write(cpu.GPr[SP].u16, 8, (byte)(cpu.runState->Address >> 8));
            if (stackStatus < 0)
                return stackStatus;
            cpu.GPr[SP].u16--;
            cpu.instructionClocks += 3;
            stackStatus = cpu.tlb.TLB_Write(cpu.GPr[SP].u16, 8, (byte)(cpu.runState->Address));
            if (stackStatus < 0)
                return stackStatus;
            cpu.runState->Address = target;
            return 0;
        }

        private static int _ASM_RET(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            int form = instruction.Form & 31;
            int indexPair = (instruction.Form & 32) != 0 ? IX : (instruction.Form & 64) != 0 ? IY : HL;
            if (form == 1)
            {
                cpu.instructionClocks++;
                byte f = cpu.GPr[AF].u8;
                bool condition = (instruction.Reg0) switch
                {
                    0 => (f & FLAG_Z) == 0,
                    1 => (f & FLAG_Z) != 0,
                    2 => (f & FLAG_C) == 0,
                    3 => (f & FLAG_C) != 0,
                    4 => (f & FLAG_PV) == 0,
                    5 => (f & FLAG_PV) != 0,
                    6 => (f & FLAG_S) == 0,
                    7 => (f & FLAG_S) != 0,
                    _ => false
                };
                if (!condition)
                    return 0;
            }
            cpu.instructionClocks += 3;
            int stackStatus = cpu.tlb.TLB_Read(cpu.GPr[SP].u16, 8, out uint target);
            if (stackStatus < 0)
                return stackStatus;
            cpu.GPr[SP].u16++;
            cpu.instructionClocks += 3;
            stackStatus = cpu.tlb.TLB_Read(cpu.GPr[SP].u16, 8, out uint high);
            if (stackStatus < 0)
                return stackStatus;
            cpu.GPr[SP].u16++;
            target |= high << 8;
            cpu.runState->Address = target;
            return 0;
        }

        private static int _ASM_DJNZ(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            cpu.instructionClocks++;
            cpu.GPr[BC].u8H--;
            if (cpu.GPr[BC].u8H != 0)
            {
                cpu.instructionClocks += 5;
                cpu.runState->Address = unchecked((ushort)(cpu.runState->Address + (sbyte)instruction.Reg0));
            }
            return 0;
        }

        private static int _ASM_RST(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            cpu.instructionClocks++;
            cpu.GPr[SP].u16--;
            cpu.instructionClocks += 3;
            int stackStatus = cpu.tlb.TLB_Write(cpu.GPr[SP].u16, 8, (byte)(cpu.runState->Address >> 8));
            if (stackStatus < 0)
                return stackStatus;
            cpu.GPr[SP].u16--;
            cpu.instructionClocks += 3;
            stackStatus = cpu.tlb.TLB_Write(cpu.GPr[SP].u16, 8, (byte)(cpu.runState->Address));
            if (stackStatus < 0)
                return stackStatus;
            cpu.runState->Address = instruction.Reg0 << 3;
            return 0;
        }

        private static int _ASM_PUSH(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            int form = instruction.Form & 31;
            int indexPair = (instruction.Form & 32) != 0 ? IX : (instruction.Form & 64) != 0 ? IY : HL;
            int pair = instruction.Reg0 switch
            {
                0 => BC,
                1 => DE,
                2 => indexPair,
                _ => AF
            };
            uint value = cpu.GPr[pair].u16;
            cpu.instructionClocks++;
            cpu.GPr[SP].u16--;
            cpu.instructionClocks += 3;
            int stackStatus = cpu.tlb.TLB_Write(cpu.GPr[SP].u16, 8, (byte)(value >> 8));
            if (stackStatus < 0)
                return stackStatus;
            cpu.GPr[SP].u16--;
            cpu.instructionClocks += 3;
            stackStatus = cpu.tlb.TLB_Write(cpu.GPr[SP].u16, 8, (byte)(value));
            if (stackStatus < 0)
                return stackStatus;
            return 0;
        }

        private static int _ASM_POP(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            int form = instruction.Form & 31;
            int indexPair = (instruction.Form & 32) != 0 ? IX : (instruction.Form & 64) != 0 ? IY : HL;
            int pair = instruction.Reg0 switch
            {
                0 => BC,
                1 => DE,
                2 => indexPair,
                _ => AF
            };
            cpu.instructionClocks += 3;
            int stackStatus = cpu.tlb.TLB_Read(cpu.GPr[SP].u16, 8, out uint value);
            if (stackStatus < 0)
                return stackStatus;
            cpu.GPr[SP].u16++;
            cpu.instructionClocks += 3;
            stackStatus = cpu.tlb.TLB_Read(cpu.GPr[SP].u16, 8, out uint high);
            if (stackStatus < 0)
                return stackStatus;
            cpu.GPr[SP].u16++;
            value |= high << 8;
            cpu.GPr[pair].u16 = (ushort)value;
            return 0;
        }

        private static int _ASM_EX(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            int form = instruction.Form & 31;
            int indexPair = (instruction.Form & 32) != 0 ? IX : (instruction.Form & 64) != 0 ? IY : HL;
            switch (form)
            {
                case 0:
                {
                    ushort value = cpu.GPr[AF].u16;
                    cpu.GPr[AF].u16 = cpu.GPr[AF2].u16;
                    cpu.GPr[AF2].u16 = value;
                    break;
                }
                case 1:
                {
                    cpu.instructionClocks += 3;
                    ushort address = cpu.GPr[SP].u16;
                    cpu.instructionClocks += 3;
                    int readStatus = cpu.tlb.TLB_Read(address, 8, out uint value);
                    if (readStatus < 0)
                        return readStatus;
                    cpu.instructionClocks += 3;
                    readStatus = cpu.tlb.TLB_Read(unchecked((ushort)(address + 1)), 8, out uint high);
                    if (readStatus < 0)
                        return readStatus;
                    value |= high << 8;
                    uint old = cpu.GPr[indexPair].u16;
                    cpu.instructionClocks += 3;
                    int writeStatus = cpu.tlb.TLB_Write(address, 8, (byte)(old));
                    if (writeStatus < 0)
                        return writeStatus;
                    cpu.instructionClocks += 3;
                    writeStatus = cpu.tlb.TLB_Write(unchecked((ushort)(address + 1)), 8, (byte)(old >> 8));
                    if (writeStatus < 0)
                        return writeStatus;
                    cpu.GPr[indexPair].u16 = (ushort)value;
                    break;
                }
                case 2:
                {
                    ushort value = cpu.GPr[DE].u16;
                    cpu.GPr[DE].u16 = cpu.GPr[HL].u16;
                    cpu.GPr[HL].u16 = value;
                    break;
                }
            }
            return 0;
        }

        private static int _ASM_EXX(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            for (int reg = BC; reg <= HL; reg++)
            {
                ushort value = cpu.GPr[reg].u16;
                cpu.GPr[reg].u16 = cpu.GPr[reg + 4].u16;
                cpu.GPr[reg + 4].u16 = value;
            }
            return 0;
        }

        private static int _ASM_IM(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            *cpu.IM = instruction.Reg0 switch
            {
                2 or 6 => 1,
                3 or 7 => 2,
                _ => 0
            };
            return 0;
        }

        private static int _ASM_DI(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            *cpu.IFF1 = 0;
            *cpu.IFF2 = 0;
            cpu.InterruptDelay = 0;
            return 0;
        }

        private static int _ASM_EI(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            *cpu.IFF1 = 1;
            *cpu.IFF2 = 1;
            cpu.InterruptDelay = 2;
            return 0;
        }

        private static int _ASM_HALT(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            cpu.Halted = true;
            return 0;
        }

        private static int _ASM_NOP(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            return 0;
        }

        private static int _ASM_RETN(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            cpu.instructionClocks += 3;
            int stackStatus = cpu.tlb.TLB_Read(cpu.GPr[SP].u16, 8, out uint target);
            if (stackStatus < 0)
                return stackStatus;
            cpu.GPr[SP].u16++;
            cpu.instructionClocks += 3;
            stackStatus = cpu.tlb.TLB_Read(cpu.GPr[SP].u16, 8, out uint high);
            if (stackStatus < 0)
                return stackStatus;
            cpu.GPr[SP].u16++;
            target |= high << 8;
            cpu.runState->Address = target;
            *cpu.IFF1 = *cpu.IFF2;
            return 0;
        }

        private static int _ASM_RETI(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            cpu.instructionClocks += 3;
            int stackStatus = cpu.tlb.TLB_Read(cpu.GPr[SP].u16, 8, out uint target);
            if (stackStatus < 0)
                return stackStatus;
            cpu.GPr[SP].u16++;
            cpu.instructionClocks += 3;
            stackStatus = cpu.tlb.TLB_Read(cpu.GPr[SP].u16, 8, out uint high);
            if (stackStatus < 0)
                return stackStatus;
            cpu.GPr[SP].u16++;
            target |= high << 8;
            cpu.runState->Address = target;
            *cpu.IFF1 = *cpu.IFF2;
            return 0;
        }

        private static int _ASM_RLD(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            cpu.instructionClocks += 4;
            ushort address = cpu.GPr[HL].u16;
            cpu.instructionClocks += 3;
            int readStatus = cpu.tlb.TLB_Read(address, 8, out uint old);
            if (readStatus < 0)
                return readStatus;
            byte accumulator = cpu.GPr[AF].u8H;
            byte value = (byte)((old << 4) | (accumulator & 15));
            accumulator = (byte)((accumulator & 0xF0) | (old >> 4));
            cpu.instructionClocks += 3;
            int writeStatus = cpu.tlb.TLB_Write(address, 8, (byte)(value));
            if (writeStatus < 0)
                return writeStatus;
            cpu.GPr[AF].u8H = accumulator;
            cpu.GPr[AF].u8 = (byte)(((accumulator) & (FLAG_S | FLAG_Y | FLAG_X)) |
                ((byte)(accumulator) == 0 ? FLAG_Z : 0) |
                ((BitOperations.PopCount((uint)(byte)(accumulator)) & 1) == 0 ? FLAG_PV : 0) |
                (cpu.GPr[AF].u8 & FLAG_C));
            return 0;
        }

        private static int _ASM_RRD(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            cpu.instructionClocks += 4;
            ushort address = cpu.GPr[HL].u16;
            cpu.instructionClocks += 3;
            int readStatus = cpu.tlb.TLB_Read(address, 8, out uint old);
            if (readStatus < 0)
                return readStatus;
            byte accumulator = cpu.GPr[AF].u8H;
            byte value = (byte)((old >> 4) | (accumulator << 4));
            accumulator = (byte)((accumulator & 0xF0) | (old & 15));
            cpu.instructionClocks += 3;
            int writeStatus = cpu.tlb.TLB_Write(address, 8, (byte)(value));
            if (writeStatus < 0)
                return writeStatus;
            cpu.GPr[AF].u8H = accumulator;
            cpu.GPr[AF].u8 = (byte)(((accumulator) & (FLAG_S | FLAG_Y | FLAG_X)) |
                ((byte)(accumulator) == 0 ? FLAG_Z : 0) |
                ((BitOperations.PopCount((uint)(byte)(accumulator)) & 1) == 0 ? FLAG_PV : 0) |
                (cpu.GPr[AF].u8 & FLAG_C));
            return 0;
        }

        private static int _ASM_LDI(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            cpu.instructionClocks += 2;
            ushort address = cpu.GPr[HL].u16;
            cpu.instructionClocks += 3;
            int readStatus = cpu.tlb.TLB_Read(address, 8, out uint value);
            if (readStatus < 0)
                return readStatus;
            cpu.instructionClocks += 3;
            int writeStatus = cpu.tlb.TLB_Write(cpu.GPr[DE].u16, 8, (byte)(value));
            if (writeStatus < 0)
                return writeStatus;
            cpu.GPr[DE].u16++;
            cpu.GPr[HL].u16++;
            cpu.GPr[BC].u16--;
            uint xy = (uint)cpu.GPr[AF].u8H + value;
            cpu.GPr[AF].u8 = (byte)((cpu.GPr[AF].u8 & (FLAG_S | FLAG_Z | FLAG_C)) |
                (cpu.GPr[BC].u16 != 0 ? FLAG_PV : 0) | (xy & FLAG_X) | ((xy & 2) << 4));
            return 0;
        }

        private static int _ASM_LDD(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            cpu.instructionClocks += 2;
            ushort address = cpu.GPr[HL].u16;
            cpu.instructionClocks += 3;
            int readStatus = cpu.tlb.TLB_Read(address, 8, out uint value);
            if (readStatus < 0)
                return readStatus;
            cpu.instructionClocks += 3;
            int writeStatus = cpu.tlb.TLB_Write(cpu.GPr[DE].u16, 8, (byte)(value));
            if (writeStatus < 0)
                return writeStatus;
            cpu.GPr[DE].u16--;
            cpu.GPr[HL].u16--;
            cpu.GPr[BC].u16--;
            uint xy = (uint)cpu.GPr[AF].u8H + value;
            cpu.GPr[AF].u8 = (byte)((cpu.GPr[AF].u8 & (FLAG_S | FLAG_Z | FLAG_C)) |
                (cpu.GPr[BC].u16 != 0 ? FLAG_PV : 0) | (xy & FLAG_X) | ((xy & 2) << 4));
            return 0;
        }

        private static int _ASM_LDIR(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            cpu.instructionClocks += 2;
            ushort address = cpu.GPr[HL].u16;
            cpu.instructionClocks += 3;
            int readStatus = cpu.tlb.TLB_Read(address, 8, out uint value);
            if (readStatus < 0)
                return readStatus;
            cpu.instructionClocks += 3;
            int writeStatus = cpu.tlb.TLB_Write(cpu.GPr[DE].u16, 8, (byte)(value));
            if (writeStatus < 0)
                return writeStatus;
            cpu.GPr[DE].u16++;
            cpu.GPr[HL].u16++;
            cpu.GPr[BC].u16--;
            uint xy = (uint)cpu.GPr[AF].u8H + value;
            cpu.GPr[AF].u8 = (byte)((cpu.GPr[AF].u8 & (FLAG_S | FLAG_Z | FLAG_C)) |
                (cpu.GPr[BC].u16 != 0 ? FLAG_PV : 0) | (xy & FLAG_X) | ((xy & 2) << 4));
            if (cpu.GPr[BC].u16 != 0)
            {
                cpu.instructionClocks += 5;
                cpu.runState->Address = unchecked((ushort)(cpu.runState->Address - 2));
            }
            return 0;
        }

        private static int _ASM_LDDR(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            cpu.instructionClocks += 2;
            ushort address = cpu.GPr[HL].u16;
            cpu.instructionClocks += 3;
            int readStatus = cpu.tlb.TLB_Read(address, 8, out uint value);
            if (readStatus < 0)
                return readStatus;
            cpu.instructionClocks += 3;
            int writeStatus = cpu.tlb.TLB_Write(cpu.GPr[DE].u16, 8, (byte)(value));
            if (writeStatus < 0)
                return writeStatus;
            cpu.GPr[DE].u16--;
            cpu.GPr[HL].u16--;
            cpu.GPr[BC].u16--;
            uint xy = (uint)cpu.GPr[AF].u8H + value;
            cpu.GPr[AF].u8 = (byte)((cpu.GPr[AF].u8 & (FLAG_S | FLAG_Z | FLAG_C)) |
                (cpu.GPr[BC].u16 != 0 ? FLAG_PV : 0) | (xy & FLAG_X) | ((xy & 2) << 4));
            if (cpu.GPr[BC].u16 != 0)
            {
                cpu.instructionClocks += 5;
                cpu.runState->Address = unchecked((ushort)(cpu.runState->Address - 2));
            }
            return 0;
        }

        private static int _ASM_CPI(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            cpu.instructionClocks += 5;
            ushort address = cpu.GPr[HL].u16;
            cpu.instructionClocks += 3;
            int readStatus = cpu.tlb.TLB_Read(address, 8, out uint value);
            if (readStatus < 0)
                return readStatus;
            cpu.GPr[HL].u16++;
            cpu.GPr[BC].u16--;
            int result = cpu.GPr[AF].u8H - (int)value;
            int half = ((cpu.GPr[AF].u8H ^ value ^ (uint)result) & 16) != 0 ? FLAG_H : 0;
            int xy = result - (half != 0 ? 1 : 0);
            cpu.GPr[AF].u8 = (byte)((cpu.GPr[AF].u8 & FLAG_C) | FLAG_N | half |
                (result & FLAG_S) | ((byte)result == 0 ? FLAG_Z : 0) |
                (cpu.GPr[BC].u16 != 0 ? FLAG_PV : 0) | (xy & FLAG_X) | ((xy & 2) << 4));
            return 0;
        }

        private static int _ASM_CPD(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            cpu.instructionClocks += 5;
            ushort address = cpu.GPr[HL].u16;
            cpu.instructionClocks += 3;
            int readStatus = cpu.tlb.TLB_Read(address, 8, out uint value);
            if (readStatus < 0)
                return readStatus;
            cpu.GPr[HL].u16--;
            cpu.GPr[BC].u16--;
            int result = cpu.GPr[AF].u8H - (int)value;
            int half = ((cpu.GPr[AF].u8H ^ value ^ (uint)result) & 16) != 0 ? FLAG_H : 0;
            int xy = result - (half != 0 ? 1 : 0);
            cpu.GPr[AF].u8 = (byte)((cpu.GPr[AF].u8 & FLAG_C) | FLAG_N | half |
                (result & FLAG_S) | ((byte)result == 0 ? FLAG_Z : 0) |
                (cpu.GPr[BC].u16 != 0 ? FLAG_PV : 0) | (xy & FLAG_X) | ((xy & 2) << 4));
            return 0;
        }

        private static int _ASM_CPIR(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            cpu.instructionClocks += 5;
            ushort address = cpu.GPr[HL].u16;
            cpu.instructionClocks += 3;
            int readStatus = cpu.tlb.TLB_Read(address, 8, out uint value);
            if (readStatus < 0)
                return readStatus;
            cpu.GPr[HL].u16++;
            cpu.GPr[BC].u16--;
            int result = cpu.GPr[AF].u8H - (int)value;
            int half = ((cpu.GPr[AF].u8H ^ value ^ (uint)result) & 16) != 0 ? FLAG_H : 0;
            int xy = result - (half != 0 ? 1 : 0);
            cpu.GPr[AF].u8 = (byte)((cpu.GPr[AF].u8 & FLAG_C) | FLAG_N | half |
                (result & FLAG_S) | ((byte)result == 0 ? FLAG_Z : 0) |
                (cpu.GPr[BC].u16 != 0 ? FLAG_PV : 0) | (xy & FLAG_X) | ((xy & 2) << 4));
            if (cpu.GPr[BC].u16 != 0 && (cpu.GPr[AF].u8 & FLAG_Z) == 0)
            {
                cpu.instructionClocks += 5;
                cpu.runState->Address = unchecked((ushort)(cpu.runState->Address - 2));
            }
            return 0;
        }

        private static int _ASM_CPDR(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            cpu.instructionClocks += 5;
            ushort address = cpu.GPr[HL].u16;
            cpu.instructionClocks += 3;
            int readStatus = cpu.tlb.TLB_Read(address, 8, out uint value);
            if (readStatus < 0)
                return readStatus;
            cpu.GPr[HL].u16--;
            cpu.GPr[BC].u16--;
            int result = cpu.GPr[AF].u8H - (int)value;
            int half = ((cpu.GPr[AF].u8H ^ value ^ (uint)result) & 16) != 0 ? FLAG_H : 0;
            int xy = result - (half != 0 ? 1 : 0);
            cpu.GPr[AF].u8 = (byte)((cpu.GPr[AF].u8 & FLAG_C) | FLAG_N | half |
                (result & FLAG_S) | ((byte)result == 0 ? FLAG_Z : 0) |
                (cpu.GPr[BC].u16 != 0 ? FLAG_PV : 0) | (xy & FLAG_X) | ((xy & 2) << 4));
            if (cpu.GPr[BC].u16 != 0 && (cpu.GPr[AF].u8 & FLAG_Z) == 0)
            {
                cpu.instructionClocks += 5;
                cpu.runState->Address = unchecked((ushort)(cpu.runState->Address - 2));
            }
            return 0;
        }

        private static int _ASM_IN(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            cpu.instructionClocks += 4;
            int form = instruction.Form & 31;
            int indexPair = (instruction.Form & 32) != 0 ? IX : (instruction.Form & 64) != 0 ? IY : HL;
            byte value = 0xFF;
            if (form == 0)
                cpu.GPr[AF].u8H = value;
            else
            {
                if (instruction.Reg0 != 6)
                {
                    switch (instruction.Reg0)
                    {
                        case 0:
                            cpu.GPr[BC].u8H = (byte)(value);
                            break;
                        case 1:
                            cpu.GPr[BC].u8 = (byte)(value);
                            break;
                        case 2:
                            cpu.GPr[DE].u8H = (byte)(value);
                            break;
                        case 3:
                            cpu.GPr[DE].u8 = (byte)(value);
                            break;
                        case 4:
                            cpu.GPr[HL].u8H = (byte)(value);
                            break;
                        case 5:
                            cpu.GPr[HL].u8 = (byte)(value);
                            break;
                        case 6:
                            cpu.instructionClocks += 3;
                            int status = cpu.tlb.TLB_Write(unchecked((ushort)(cpu.GPr[HL].u16 + (sbyte)(0))), 8, (byte)(value));
                            if (status < 0)
                                return status;
                            break;
                        default:
                            cpu.GPr[AF].u8H = (byte)(value);
                            break;
                    }
                }
                cpu.GPr[AF].u8 = (byte)(((value) & (FLAG_S | FLAG_Y | FLAG_X)) |
                    ((byte)(value) == 0 ? FLAG_Z : 0) |
                    ((BitOperations.PopCount((uint)(byte)(value)) & 1) == 0 ? FLAG_PV : 0) |
                    (cpu.GPr[AF].u8 & FLAG_C));
            }
            return 0;
        }

        private static int _ASM_OUT(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            cpu.instructionClocks += 4;
            // No device is connected to the Z80 I/O request bus on Genesis.
            return 0;
        }

        private static int _ASM_INI(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            cpu.instructionClocks += 5;
            ushort address = cpu.GPr[HL].u16;
            uint value = 0xFF;
            cpu.instructionClocks += 3;
            int writeStatus = cpu.tlb.TLB_Write(address, 8, (byte)(value));
            if (writeStatus < 0)
                return writeStatus;
            cpu.GPr[HL].u16++;
            cpu.GPr[BC].u8H--;
            uint sum = value + (byte)(cpu.GPr[BC].u8 + 1);
            byte counter = cpu.GPr[BC].u8H;
            cpu.GPr[AF].u8 = (byte)((counter & (FLAG_S | FLAG_Y | FLAG_X)) |
                (counter == 0 ? FLAG_Z : 0) | (sum > 255 ? FLAG_H | FLAG_C : 0) |
                ((value & 128) != 0 ? FLAG_N : 0) |
                ((BitOperations.PopCount((sum & 7) ^ counter) & 1) == 0 ? FLAG_PV : 0));
            return 0;
        }

        private static int _ASM_IND(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            cpu.instructionClocks += 5;
            ushort address = cpu.GPr[HL].u16;
            uint value = 0xFF;
            cpu.instructionClocks += 3;
            int writeStatus = cpu.tlb.TLB_Write(address, 8, (byte)(value));
            if (writeStatus < 0)
                return writeStatus;
            cpu.GPr[HL].u16--;
            cpu.GPr[BC].u8H--;
            uint sum = value + (byte)(cpu.GPr[BC].u8 - 1);
            byte counter = cpu.GPr[BC].u8H;
            cpu.GPr[AF].u8 = (byte)((counter & (FLAG_S | FLAG_Y | FLAG_X)) |
                (counter == 0 ? FLAG_Z : 0) | (sum > 255 ? FLAG_H | FLAG_C : 0) |
                ((value & 128) != 0 ? FLAG_N : 0) |
                ((BitOperations.PopCount((sum & 7) ^ counter) & 1) == 0 ? FLAG_PV : 0));
            return 0;
        }

        private static int _ASM_INIR(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            cpu.instructionClocks += 5;
            ushort address = cpu.GPr[HL].u16;
            uint value = 0xFF;
            cpu.instructionClocks += 3;
            int writeStatus = cpu.tlb.TLB_Write(address, 8, (byte)(value));
            if (writeStatus < 0)
                return writeStatus;
            cpu.GPr[HL].u16++;
            cpu.GPr[BC].u8H--;
            uint sum = value + (byte)(cpu.GPr[BC].u8 + 1);
            byte counter = cpu.GPr[BC].u8H;
            cpu.GPr[AF].u8 = (byte)((counter & (FLAG_S | FLAG_Y | FLAG_X)) |
                (counter == 0 ? FLAG_Z : 0) | (sum > 255 ? FLAG_H | FLAG_C : 0) |
                ((value & 128) != 0 ? FLAG_N : 0) |
                ((BitOperations.PopCount((sum & 7) ^ counter) & 1) == 0 ? FLAG_PV : 0));
            if (counter != 0)
            {
                cpu.instructionClocks += 5;
                cpu.runState->Address = unchecked((ushort)(cpu.runState->Address - 2));
            }
            return 0;
        }

        private static int _ASM_INDR(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            cpu.instructionClocks += 5;
            ushort address = cpu.GPr[HL].u16;
            uint value = 0xFF;
            cpu.instructionClocks += 3;
            int writeStatus = cpu.tlb.TLB_Write(address, 8, (byte)(value));
            if (writeStatus < 0)
                return writeStatus;
            cpu.GPr[HL].u16--;
            cpu.GPr[BC].u8H--;
            uint sum = value + (byte)(cpu.GPr[BC].u8 - 1);
            byte counter = cpu.GPr[BC].u8H;
            cpu.GPr[AF].u8 = (byte)((counter & (FLAG_S | FLAG_Y | FLAG_X)) |
                (counter == 0 ? FLAG_Z : 0) | (sum > 255 ? FLAG_H | FLAG_C : 0) |
                ((value & 128) != 0 ? FLAG_N : 0) |
                ((BitOperations.PopCount((sum & 7) ^ counter) & 1) == 0 ? FLAG_PV : 0));
            if (counter != 0)
            {
                cpu.instructionClocks += 5;
                cpu.runState->Address = unchecked((ushort)(cpu.runState->Address - 2));
            }
            return 0;
        }

        private static int _ASM_OUTI(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            cpu.instructionClocks += 5;
            ushort address = cpu.GPr[HL].u16;
            cpu.instructionClocks += 3;
            int readStatus = cpu.tlb.TLB_Read(address, 8, out uint value);
            if (readStatus < 0)
                return readStatus;
            cpu.GPr[HL].u16++;
            cpu.GPr[BC].u8H--;
            uint sum = value + cpu.GPr[HL].u8;
            byte counter = cpu.GPr[BC].u8H;
            cpu.GPr[AF].u8 = (byte)((counter & (FLAG_S | FLAG_Y | FLAG_X)) |
                (counter == 0 ? FLAG_Z : 0) | (sum > 255 ? FLAG_H | FLAG_C : 0) |
                ((value & 128) != 0 ? FLAG_N : 0) |
                ((BitOperations.PopCount((sum & 7) ^ counter) & 1) == 0 ? FLAG_PV : 0));
            return 0;
        }

        private static int _ASM_OUTD(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            cpu.instructionClocks += 5;
            ushort address = cpu.GPr[HL].u16;
            cpu.instructionClocks += 3;
            int readStatus = cpu.tlb.TLB_Read(address, 8, out uint value);
            if (readStatus < 0)
                return readStatus;
            cpu.GPr[HL].u16--;
            cpu.GPr[BC].u8H--;
            uint sum = value + cpu.GPr[HL].u8;
            byte counter = cpu.GPr[BC].u8H;
            cpu.GPr[AF].u8 = (byte)((counter & (FLAG_S | FLAG_Y | FLAG_X)) |
                (counter == 0 ? FLAG_Z : 0) | (sum > 255 ? FLAG_H | FLAG_C : 0) |
                ((value & 128) != 0 ? FLAG_N : 0) |
                ((BitOperations.PopCount((sum & 7) ^ counter) & 1) == 0 ? FLAG_PV : 0));
            return 0;
        }

        private static int _ASM_OTIR(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            cpu.instructionClocks += 5;
            ushort address = cpu.GPr[HL].u16;
            cpu.instructionClocks += 3;
            int readStatus = cpu.tlb.TLB_Read(address, 8, out uint value);
            if (readStatus < 0)
                return readStatus;
            cpu.GPr[HL].u16++;
            cpu.GPr[BC].u8H--;
            uint sum = value + cpu.GPr[HL].u8;
            byte counter = cpu.GPr[BC].u8H;
            cpu.GPr[AF].u8 = (byte)((counter & (FLAG_S | FLAG_Y | FLAG_X)) |
                (counter == 0 ? FLAG_Z : 0) | (sum > 255 ? FLAG_H | FLAG_C : 0) |
                ((value & 128) != 0 ? FLAG_N : 0) |
                ((BitOperations.PopCount((sum & 7) ^ counter) & 1) == 0 ? FLAG_PV : 0));
            if (counter != 0)
            {
                cpu.instructionClocks += 5;
                cpu.runState->Address = unchecked((ushort)(cpu.runState->Address - 2));
            }
            return 0;
        }

        private static int _ASM_OTDR(Z80 cpu, ref ISA.ICacheEntry instruction)
        {
            cpu.instructionClocks += 5;
            ushort address = cpu.GPr[HL].u16;
            cpu.instructionClocks += 3;
            int readStatus = cpu.tlb.TLB_Read(address, 8, out uint value);
            if (readStatus < 0)
                return readStatus;
            cpu.GPr[HL].u16--;
            cpu.GPr[BC].u8H--;
            uint sum = value + cpu.GPr[HL].u8;
            byte counter = cpu.GPr[BC].u8H;
            cpu.GPr[AF].u8 = (byte)((counter & (FLAG_S | FLAG_Y | FLAG_X)) |
                (counter == 0 ? FLAG_Z : 0) | (sum > 255 ? FLAG_H | FLAG_C : 0) |
                ((value & 128) != 0 ? FLAG_N : 0) |
                ((BitOperations.PopCount((sum & 7) ^ counter) & 1) == 0 ? FLAG_PV : 0));
            if (counter != 0)
            {
                cpu.instructionClocks += 5;
                cpu.runState->Address = unchecked((ushort)(cpu.runState->Address - 2));
            }
            return 0;
        }
    }
}
