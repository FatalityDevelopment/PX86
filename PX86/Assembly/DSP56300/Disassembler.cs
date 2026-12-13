using System.Numerics;
using System.Runtime.CompilerServices;
namespace PX86;
public static partial class DSP56300
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FetchIndex(uint opcode) => FetchForms[(FetchSubTable[(FetchTable[(opcode >> 16) & 255] << 8) | ((opcode >> 8) & 255)] << 8) | (opcode & 255)];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Fetch(uint opcode, ref ICacheEntry entry)
    {
        ref readonly DecodeEntry form = ref DecodeTable[FetchIndex(opcode)];
        entry = default;
        entry.Index = form.Index;
        entry.Form = form.Form;
        entry.Width = form.Width;
        entry.Reg3 = opcode & 0xFFFFFF;
        return form.Result < 0 ? form.Result : form.Index;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Operand(uint opcode, uint extension, in OperandField field)
    {
        uint value = (BitOperations.RotateRight(opcode, field.Shift0) & field.Mask0)
                   | (BitOperations.RotateRight(opcode, field.Shift1) & field.Mask1)
                   | field.Constant | (extension & field.ExtensionMask);
        return (uint)((int)(value << field.SignShift) >> field.SignShift) & 0xFFFFFFu | (value & 0xFF000000u);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int FetchRegs(ref ICacheEntry entry, uint extension)
    {
        ref readonly DecodeEntry form = ref DecodeTable[FetchIndex(entry.Reg3)];
        entry.Reg0 = Operand(entry.Reg3, extension, form.Reg0);
        entry.Reg1 = Operand(entry.Reg3, extension, form.Reg1);
        entry.Reg2 = Operand(entry.Reg3, extension, form.Reg2);
        return form.Result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Decode(uint opcode, uint extension, ref ICacheEntry entry)
    {
        opcode &= 0xFFFFFF;
        ref readonly DecodeEntry form = ref DecodeTable[FetchIndex(opcode)];
        entry.Index = form.Index;
        entry.Form = form.Form;
        entry.Width = form.Width;
        entry.Reg0 = Operand(opcode, extension, form.Reg0);
        entry.Reg1 = Operand(opcode, extension, form.Reg1);
        entry.Reg2 = Operand(opcode, extension, form.Reg2);
        entry.Reg3 = opcode;
        return form.Result;
    }
    public static string Disassemble(uint opcode,uint extension=0)
    {
        ICacheEntry e=default; if(Decode(opcode,extension,ref e)<0) return $"DC ${opcode&0xFFFFFF:X6}";
        if ((e.Form & 128) != 0) return $"{Instructions[e.Index].Instruction} {ParallelName(ref e,extension)}".TrimEnd();
        return e.Index switch
        {
            OpIndexes.ASM_NOP=>"NOP",OpIndexes.ASM_RTI=>"RTI",OpIndexes.ASM_RTS=>"RTS",OpIndexes.ASM_WAIT=>"WAIT",OpIndexes.ASM_STOP=>"STOP",OpIndexes.ASM_ENDDO=>"ENDDO",
            OpIndexes.ASM_JMP=>$"JMP {JumpAddress(ref e)}",OpIndexes.ASM_JSR=>$"JSR {JumpAddress(ref e)}",
            OpIndexes.ASM_JCC=>$"J{Conditions[e.Reg1]} {JumpAddress(ref e)}",OpIndexes.ASM_JSCC=>$"JS{Conditions[e.Reg1]} {JumpAddress(ref e)}",
            OpIndexes.ASM_REP=>$"REP {LoopSource(ref e)}",OpIndexes.ASM_DO or OpIndexes.ASM_DOR=>$"{Instructions[e.Index].Instruction} {LoopSource(ref e)},${e.Reg1:X6}",
            OpIndexes.ASM_LUA=>$"LUA {(e.Form==0?DisplacementAddress(e.Reg1,e.Reg2):EffectiveAddress(e.Reg1))},{RegisterName(e.Reg0)}",
            OpIndexes.ASM_LRA=>$"LRA {(e.Form==0?$"R{e.Reg1}":$"${e.Reg1:X6}")},{RegisterName(e.Reg0)}",
            OpIndexes.ASM_BRKCC=>$"BRK{Conditions[e.Reg0]}",
            OpIndexes.ASM_ASL or OpIndexes.ASM_ASR=>$"{Instructions[e.Index].Instruction} {(e.Form==1?$"#{e.Reg1}":RegisterName(ShiftRegisterNames[e.Reg1]))},{RegisterName(14+e.Reg2)},{RegisterName(14+e.Reg0)}",
            OpIndexes.ASM_LSL or OpIndexes.ASM_LSR=>$"{Instructions[e.Index].Instruction} {(e.Form==1?$"#{e.Reg1}":RegisterName(ShiftRegisterNames[e.Reg1]))},{RegisterName(14+e.Reg0)}",
            OpIndexes.ASM_CLB=>$"CLB {RegisterName(14+e.Reg1)},{RegisterName(14+e.Reg0)}",
            OpIndexes.ASM_NORM=>$"NORM R{e.Reg1},{RegisterName(14+e.Reg0)}",
            OpIndexes.ASM_NORMF or OpIndexes.ASM_MERGE=>$"{Instructions[e.Index].Instruction} {RegisterName(ShiftRegisterNames[e.Reg1])},{RegisterName(14+e.Reg0)}",
            OpIndexes.ASM_DIV=>$"DIV {RegisterName(MulRegisterNames[e.Reg1])},{RegisterName(14+e.Reg0)}",
            OpIndexes.ASM_VSL=>$"VSL {RegisterName(14+e.Reg0)},{e.Reg2},L:{EffectiveAddress(e.Reg1)}",
            OpIndexes.ASM_MPYI or OpIndexes.ASM_MPYRI or OpIndexes.ASM_MACI or OpIndexes.ASM_MACRI=>$"{Instructions[e.Index].Instruction} {((e.Reg2&4)!=0?"-":"")}#${e.Reg1:X6},{RegisterName(MulRegisterNames[e.Reg2&3])},{RegisterName(14+e.Reg0)}",
            OpIndexes.ASM_MPY or OpIndexes.ASM_MPYR or OpIndexes.ASM_MAC or OpIndexes.ASM_MACR when e.Form==1=>$"{Instructions[e.Index].Instruction} {((e.Reg2&4)!=0?"-":"")}{RegisterName(ShiftMulRegisterNames[e.Reg2&3])},#{e.Reg1},{RegisterName(14+e.Reg0)}",
            OpIndexes.ASM_EXTRACT or OpIndexes.ASM_EXTRACTU=>$"{Instructions[e.Index].Instruction} {(e.Form==0?RegisterName(ShiftRegisterNames[e.Reg1]):$"#${e.Reg1:X6}")},{RegisterName(14+e.Reg2)},{RegisterName(14+e.Reg0)}",
            OpIndexes.ASM_INSERT=>$"INSERT {(e.Form==0?RegisterName(ShiftRegisterNames[e.Reg1]):$"#${e.Reg1:X6}")},{RegisterName(FieldRegisterNames[e.Reg2])},{RegisterName(14+e.Reg0)}",
            OpIndexes.ASM_ANDI=>$"ANDI #${e.Reg1:X2},{(e.Reg0==0?"MR":e.Reg0==1?"CCR":"OMR")}",
            OpIndexes.ASM_ORI=>$"ORI #${e.Reg1:X2},{(e.Reg0==0?"MR":e.Reg0==1?"CCR":"OMR")}",
            OpIndexes.ASM_MOVE=>DisplacementMove(ref e),
            OpIndexes.ASM_MOVEC=>$"MOVEC #${e.Reg1:X6},{RegisterName(e.Reg0)}",
            OpIndexes.ASM_MOVEP=>$"MOVEP ${opcode:X6}",
            OpIndexes.ASM_MOVEM=>$"MOVEM ${opcode:X6}",
            OpIndexes.ASM_BCLR or OpIndexes.ASM_BSET or OpIndexes.ASM_BCHG or OpIndexes.ASM_BTST or OpIndexes.ASM_JCLR or OpIndexes.ASM_JSET or OpIndexes.ASM_JSCLR or OpIndexes.ASM_JSSET or OpIndexes.ASM_BRCLR or OpIndexes.ASM_BRSET or OpIndexes.ASM_BSCLR or OpIndexes.ASM_BSSET=>$"{Instructions[e.Index].Instruction} #{e.Reg0},${e.Reg1:X2}",
            OpIndexes.ASM_BCC or OpIndexes.ASM_BRA or OpIndexes.ASM_BSCC or OpIndexes.ASM_BSR=>$"{Instructions[e.Index].Instruction} ${e.Reg0:X6}",
            OpIndexes.ASM_ADD or OpIndexes.ASM_OR or OpIndexes.ASM_EOR or OpIndexes.ASM_SUB or OpIndexes.ASM_CMP or OpIndexes.ASM_AND=>$"{DataALU[e.Form&7]} #${e.Reg1:X6},{(e.Reg0==0?"A":"B")}",
            OpIndexes.ASM_INC or OpIndexes.ASM_DEC=>$"{(e.Form==0?"INC":"DEC")} {(e.Reg0==0?"A":"B")}",
            _=>$"{Instructions[e.Index].Instruction} ${opcode&0xFFFFFF:X6}"
        };
    }
    private static string DisplacementMove(ref ICacheEntry e)
    {
        int displacement = (int)(e.Reg2 << 8) >> 8;
        string address = $"{(e.Form <= 2 ? "X" : "Y")}:(R{e.Reg1}{(displacement < 0 ? "-" : "+")}{System.Math.Abs(displacement)})";
        string register = RegisterName(e.Reg0);
        return (e.Form & 1) == 0 ? $"MOVE {address},{register}" : $"MOVE {register},{address}";
    }
    private static string JumpAddress(ref ICacheEntry e) => e.Form==1?EffectiveAddress(e.Reg0):$"${e.Reg0:X6}";
    private static readonly uint[] ShiftRegisterNames=[0,0,A1,B1,X0,Y0,X1,Y1];
    private static readonly uint[] FieldRegisterNames=[0,0,A0,B0,X0,Y0,X1,Y1];
    private static readonly uint[] MulRegisterNames=[X0,Y0,X1,Y1];
    private static readonly uint[] ShiftMulRegisterNames=[Y1,X0,Y0,X1];
    private static string LoopSource(ref ICacheEntry e)=>e.Form switch
    {
        0=>$"#{e.Reg0}",1=>RegisterName(e.Reg0),2=>$"{(e.Reg2==0?"X":"Y")}:${e.Reg0:X2}",
        3=>$"{(e.Reg2==0?"X":"Y")}:{EffectiveAddress(e.Reg0)}",4=>"FOREVER",_=>"?"
    };
    private static string DisplacementAddress(uint r,uint raw)
    {
        int delta=(int)(raw<<8)>>8;return $"(R{r}{(delta<0?"-":"+")}{System.Math.Abs(delta)})";
    }
    private static string EffectiveAddress(uint field)
    {
        uint r=field&7;
        return (field>>3) switch
        {
            0=>$"(R{r})-N{r}",1=>$"(R{r})+N{r}",2=>$"(R{r})-",3=>$"(R{r})+",
            4=>$"(R{r})",5=>$"(R{r}+N{r})",7=>$"-(R{r})",_=>"?"
        };
    }
    private static readonly string[] BitNames=["BCLR","BSET","BCHG","BTST","JCLR","JSET","JSCLR","JSSET","BRCLR","BRSET","BSCLR","BSSET"];
    private static readonly string[] Conditions=["CC","GE","NE","PL","NN","EC","LC","GT","CS","LT","EQ","MI","NR","ES","LS","LE"];
    private static readonly string[] DataALU=["ADD","TFR","OR","EOR","SUB","CMP","AND","CMPM"];
    private static string ParallelName(ref ICacheEntry e,uint extension) => (e.Form & 127) switch
    {
        0=>"",1=>$"{RegisterName(e.Reg1)},{RegisterName(e.Reg2)}",2=>$"#${e.Reg2:X2},{RegisterName(e.Reg1)}",
        3=>$"[X/Y move ${e.Reg3:X6}]",4=>$"[address update ${e.Reg3:X6}]",5=>$"[X/Y dual move ${e.Reg3:X6}]",6 or 7 or 8 or 9=>$"[memory/register move ${e.Reg3:X6}]",10=>$"[L move ${e.Reg3:X6}]",11=>$"IF{Conditions[e.Reg1&15]}",12=>$"IF{Conditions[e.Reg1&15]}.U",_=>""
    };
}
