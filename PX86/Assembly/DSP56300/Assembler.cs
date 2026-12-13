namespace PX86;
public static partial class DSP56300
{
    // Encode supported nonparallel forms using the shared decode metadata.
    public static int Assemble(byte index,uint operand,uint condition,out uint opcode)
    {
        opcode=0;
        switch(index)
        {
            case OpIndexes.ASM_NOP: return 0;
            case OpIndexes.ASM_RTI: opcode=4; return 0;
            case OpIndexes.ASM_RTS: opcode=12; return 0;
            case OpIndexes.ASM_WAIT: opcode=0x86; return 0;
            case OpIndexes.ASM_STOP: opcode=0x87; return 0;
            case OpIndexes.ASM_ENDDO: opcode=0x8C; return 0;
            case OpIndexes.ASM_JMP: case OpIndexes.ASM_JSR: case OpIndexes.ASM_JCC: case OpIndexes.ASM_JSCC:
                if(operand>4095 || condition>15) return -1;
                opcode=(index==OpIndexes.ASM_JMP?0x0C0000u:index==OpIndexes.ASM_JSR?0x0D0000u:index==OpIndexes.ASM_JCC?0x0E0000u:0x0F0000u)|operand;
                if(index==OpIndexes.ASM_JCC||index==OpIndexes.ASM_JSCC) opcode|=condition<<12;
                return 0;
            case OpIndexes.ASM_REP: case OpIndexes.ASM_DO: case OpIndexes.ASM_DOR:
                if(operand>4095) return -1;
                opcode=(index==OpIndexes.ASM_REP?0x0600A0u:index==OpIndexes.ASM_DOR?0x060090u:0x060080u)|((operand&255)<<8)|(operand>>8); return 0;
            default: return -2;
        }
    }
    public static int AssembleMove(uint space, bool read, uint addressRegister, int displacement, uint register, out uint opcode, out uint extension)
    {
        opcode = extension = 0;
        if (space > 1 || addressRegister > 7 || !IsRegister(register) || displacement < -8388608 || displacement > 8388607) return -1;
        if (register < 16 && displacement >= -64 && displacement <= 63)
        {
            uint offset = (uint)displacement & 127;
            opcode = 0x020080 | ((offset >> 1) << 11) | (addressRegister << 8) | ((offset & 1) << 6) | (space << 5) | (read ? 16u : 0u) | register;
            return 1;
        }
        opcode = (space == 0 ? 0x0A7080u : 0x0B7080u) | (addressRegister << 8) | (read ? 64u : 0u) | register;
        extension = (uint)displacement & 0xFFFFFF;
        return 2;
    }
    public static int AssembleLUA(uint addressRegister,int displacement,uint register,out uint opcode)
    {
        opcode=0;
        if(addressRegister>7||displacement< -64||displacement>63||register<16||register>31)return -1;
        uint offset=(uint)displacement&127;
        opcode=0x040000|((offset>>4)<<11)|(addressRegister<<8)|((offset&15)<<4)|(register-16);
        return 1;
    }
    public static int AssembleLUA(uint effectiveAddress,uint register,out uint opcode)
    {
        opcode=0;
        if(effectiveAddress>31||register>31||!IsRegister(register))return -1;
        opcode=0x044000|(effectiveAddress<<8)|register;return 1;
    }
    public static int AssembleLRA(uint addressRegister,uint register,out uint opcode)
    {
        opcode=0;if(addressRegister>7||register>31||!IsRegister(register))return -1;
        opcode=0x04C000|(addressRegister<<8)|register;return 1;
    }
    public static int AssembleLRA(int displacement,uint register,out uint opcode,out uint extension)
    {
        opcode=extension=0;if(displacement< -8388608||displacement>8388607||register>31||!IsRegister(register))return -1;
        opcode=0x044040|register;extension=(uint)displacement&0xFFFFFF;return 2;
    }
}
