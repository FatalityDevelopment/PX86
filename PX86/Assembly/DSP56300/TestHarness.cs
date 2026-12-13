namespace PX86;
public static partial class DSP56300
{
    public static int TestHarness()
    {
        ICacheEntry entry=default;
        if(Decode(0,0,ref entry)<0 || entry.Index!=OpIndexes.ASM_NOP || entry.Width!=1)return -1;
        if (Decode(0x200040,0,ref entry)<0 || entry.Index!=OpIndexes.ASM_ADD || entry.Reg0!=(4u | ((uint)X0<<8))) return -1;
        if (Decode(0x200013,0,ref entry)<0 || entry.Index!=OpIndexes.ASM_CLR) return -1;
        if (Decode(0x200000,0,ref entry)<0 || entry.Index!=OpIndexes.ASM_MOVE) return -1;
        if (Decode(0x200080,0,ref entry)<0 || entry.Index!=OpIndexes.ASM_MPY) return -1;
        if (Decode(0x200004,0,ref entry)>=0) return -1;
        if (Decode(0x0D10C0,0x123,ref entry)<0 || entry.Index!=OpIndexes.ASM_BRA) return -1;
        if (Decode(0x000008,0,ref entry)<0 || entry.Index!=OpIndexes.ASM_INC) return -1;
        if (Decode(0x00000A,0,ref entry)<0 || entry.Index!=OpIndexes.ASM_DEC) return -1;
        if(Decode(0x0BF080,0xAC,ref entry)<0 || entry.Index!=OpIndexes.ASM_JSR || entry.Width!=2 || entry.Reg0!=0xAC)return -1;
        if(Decode(0x0AF080,0x123456,ref entry)<0 || entry.Index!=OpIndexes.ASM_JMP || entry.Width!=2 || entry.Reg0!=0x123456)return -1;
        if(Decode(0x0AE080,0,ref entry)<0 || entry.Index!=OpIndexes.ASM_JMP || entry.Width!=1 || entry.Reg0!=0x20)return -1;
        if(Decode(0x06C420,0,ref entry)<0 || entry.Index!=OpIndexes.ASM_REP || entry.Form!=1 || entry.Reg0!=X0)return -1;
        for (uint space = 0; space < 2; space++)
        for (uint read = 0; read < 2; read++)
        for (uint r = 0; r < 8; r++)
        for (uint disp = 0; disp < 128; disp++)
        for (uint reg = 4; reg < 16; reg++)
        {
            uint op = 0x020080 | ((disp >> 1) << 11) | (r << 8) | ((disp & 1) << 6) | (space << 5) | (read << 4) | reg;
            uint offset = (uint)((int)(disp << 25) >> 25) & 0xFFFFFF;
            if (Decode(op, 0, ref entry) != 0 || entry.Index != OpIndexes.ASM_MOVE || entry.Width != 1 || entry.Form != 1 + space * 2 + read || entry.Reg0 != reg || entry.Reg1 != r || entry.Reg2 != offset) return -1;
        }
        if (Decode(0x021594, 0, ref entry) != 0 || entry.Index != OpIndexes.ASM_MOVE || entry.Reg0 != X0 || entry.Reg1 != 5 || entry.Reg2 != 4) return -1;
        if (Decode(0x0B75C4, 0xFFFFFC, ref entry) != 0 || entry.Form != 4 || entry.Width != 2 || entry.Reg0 != X0 || entry.Reg1 != 5 || entry.Reg2 != 0xFFFFFC) return -1;
        if (Decode(0x0405B0, 0, ref entry) != 0 || entry.Index != OpIndexes.ASM_LUA || entry.Width != 1 || entry.Reg0 != R0 || entry.Reg1 != 5 || entry.Reg2 != 11) return -1;
        for (uint r=0;r<8;r++)
        for (int displacement=-64;displacement<=63;displacement++)
        for (uint dest=16;dest<32;dest++)
        {
            if(AssembleLUA(r,displacement,dest,out uint op)!=1||Decode(op,0,ref entry)!=0||entry.Index!=OpIndexes.ASM_LUA||entry.Reg0!=dest||entry.Reg1!=r||entry.Reg2!=((uint)displacement&0xFFFFFF))return -1;
        }
        if (Decode(0xC08000,0,ref entry)!=0||entry.Index!=OpIndexes.ASM_MOVE||entry.Form!=133||entry.Reg1!=0xC080)return -1;
        if (Decode(0x018040,0,ref entry)!=0||entry.Index!=OpIndexes.ASM_DIV||entry.Reg0!=0||entry.Reg1!=0)return -1;
        for(uint operand=0;operand<4096;operand++)
        {
            foreach(byte index in new byte[]{OpIndexes.ASM_JMP,OpIndexes.ASM_JSR,OpIndexes.ASM_DO,OpIndexes.ASM_REP})
            {
                if(Assemble(index,operand,0,out uint opcode)<0||Decode(opcode,0x123,ref entry)<0||entry.Index!=index||entry.Reg0!=operand)return -1;
            }
            for(uint cc=0;cc<16;cc++)
            {
                if(Assemble(OpIndexes.ASM_JCC,operand,cc,out uint opcode)<0||Decode(opcode,0,ref entry)<0||entry.Index!=OpIndexes.ASM_JCC||entry.Reg0!=operand||entry.Reg1!=cc)return -1;
                if(Assemble(OpIndexes.ASM_JSCC,operand,cc,out opcode)<0||Decode(opcode,0,ref entry)<0||entry.Index!=OpIndexes.ASM_JSCC||entry.Reg0!=operand||entry.Reg1!=cc)return -1;
            }
        }
        return 0;
    }
}
