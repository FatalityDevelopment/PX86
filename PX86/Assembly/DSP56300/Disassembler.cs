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
        if ((e.Form & 128) != 0) return $"{Instructions[e.Index].Instruction}{AluOperands(ref e)} {ParallelName(ref e,extension)}".TrimEnd();
        return e.Index switch
        {
            OpIndexes.ASM_NOP=>"NOP",OpIndexes.ASM_RTI=>"RTI",OpIndexes.ASM_RTS=>"RTS",OpIndexes.ASM_WAIT=>"WAIT",OpIndexes.ASM_STOP=>"STOP",OpIndexes.ASM_ENDDO=>"ENDDO",
            OpIndexes.ASM_JMP=>$"JMP {JumpAddress(ref e)}",OpIndexes.ASM_JSR=>$"JSR {JumpAddress(ref e)}",
            OpIndexes.ASM_JCC=>$"J{Conditions[e.Reg1]} {JumpAddress(ref e)}",OpIndexes.ASM_JSCC=>$"JS{Conditions[e.Reg1]} {JumpAddress(ref e)}",
            OpIndexes.ASM_REP=>$"REP {LoopSource(ref e)}",OpIndexes.ASM_DO or OpIndexes.ASM_DOR=>$"{Instructions[e.Index].Instruction} {LoopSource(ref e)},{(e.Index==OpIndexes.ASM_DOR?Relative(e.Reg1):$"${e.Reg1:X6}")}",
            OpIndexes.ASM_LUA=>$"LUA {(e.Form==0?DisplacementAddress(e.Reg1,e.Reg2):EffectiveAddress(e.Reg1))},{RegisterName(e.Reg0)}",
            OpIndexes.ASM_LRA=>$"LRA {(e.Form==0?$"R{e.Reg1}":Relative(e.Reg1))},{RegisterName(e.Reg0)}",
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
            OpIndexes.ASM_MPY or OpIndexes.ASM_MAC or OpIndexes.ASM_DMAC when e.Form==2||e.Index==OpIndexes.ASM_DMAC=>MixedMultiply(ref e),
            OpIndexes.ASM_CMPU=>$"CMPU {(e.Reg1<4?RegisterName(15-e.Reg0):RegisterName(MulRegisterNames[e.Reg1&3]))},{RegisterName(14+e.Reg0)}",
            OpIndexes.ASM_TCC=>$"T{Conditions[e.Reg0]}{(e.Form==2?"":$" {(e.Reg1<8?RegisterName(15-(e.Reg1&1)):RegisterName(MulRegisterNames[e.Reg1>>1&3]))},{RegisterName(14+(e.Reg1&1))}")}{(e.Form==0?"":$" R{e.Reg2&7},R{e.Reg2>>3}")}",
            OpIndexes.ASM_EXTRACT or OpIndexes.ASM_EXTRACTU=>$"{Instructions[e.Index].Instruction} {(e.Form==0?RegisterName(ShiftRegisterNames[e.Reg1]):$"#${e.Reg1:X6}")},{RegisterName(14+e.Reg2)},{RegisterName(14+e.Reg0)}",
            OpIndexes.ASM_INSERT=>$"INSERT {(e.Form==0?RegisterName(ShiftRegisterNames[e.Reg1]):$"#${e.Reg1:X6}")},{RegisterName(FieldRegisterNames[e.Reg2])},{RegisterName(14+e.Reg0)}",
            OpIndexes.ASM_ANDI=>$"ANDI #${e.Reg1:X2},{(e.Reg0==0?"MR":e.Reg0==1?"CCR":"OMR")}",
            OpIndexes.ASM_ORI=>$"ORI #${e.Reg1:X2},{(e.Reg0==0?"MR":e.Reg0==1?"CCR":"OMR")}",
            OpIndexes.ASM_MOVE=>DisplacementMove(ref e),
            OpIndexes.ASM_MOVEC=>$"MOVEC {ControlMove(ref e,extension)}",
            OpIndexes.ASM_MOVEP=>$"MOVEP {PeripheralMove(ref e,extension)}",
            OpIndexes.ASM_MOVEM=>$"MOVEM {Transfer((e.Reg3&0x8000)!=0,e.Form==1?Memory("P",e.Reg1,extension):$"P:${e.Reg1:X2}",RegisterName(e.Reg0))}",
            OpIndexes.ASM_BCLR or OpIndexes.ASM_BSET or OpIndexes.ASM_BCHG or OpIndexes.ASM_BTST or OpIndexes.ASM_JCLR or OpIndexes.ASM_JSET or OpIndexes.ASM_JSCLR or OpIndexes.ASM_JSSET or OpIndexes.ASM_BRCLR or OpIndexes.ASM_BRSET or OpIndexes.ASM_BSCLR or OpIndexes.ASM_BSSET=>$"{Instructions[e.Index].Instruction} #{e.Reg0},{BitOperand(ref e,extension)}{BitTarget(ref e)}",
            OpIndexes.ASM_BCC or OpIndexes.ASM_BRA or OpIndexes.ASM_BSCC or OpIndexes.ASM_BSR=>$"{(e.Index==OpIndexes.ASM_BCC?"B"+Conditions[e.Reg1]:e.Index==OpIndexes.ASM_BSCC?"BS"+Conditions[e.Reg1]:Instructions[e.Index].Instruction)} {(e.Form%3==2?$"R{e.Reg0}":Relative(e.Reg0))}",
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
    // A distance from the instruction itself, which * stands for.
    private static string Relative(uint distance)
    {
        int delta=(int)(distance<<8)>>8;return $"*{(delta<0?"-":"+")}${System.Math.Abs(delta):X}";
    }
    // An operand in memory: its effective address, an absolute one or an immediate in the second word.
    private static string Memory(string space,uint field,uint extension)=>field==0x34?$"#${extension:X6}":$"{space}:{(field==0x30?$"${extension:X6}":EffectiveAddress(field))}";
    private static string Transfer(bool read,string memory,string register)=>read?$"{memory},{register}":$"{register},{memory}";
    private static string BitOperand(ref ICacheEntry e,uint extension)
    {
        string space=(e.Reg3&0x40)==0?"X":"Y";
        return (e.Form>=48?4:e.Form&3) switch
        {
            0=>$"{space}:${e.Reg1:X2}",1=>Memory(space,e.Reg1,extension),2=>$"{space}:${0xFFFFC0+e.Reg1:X6}",3=>RegisterName(e.Reg1),_=>$"{space}:${0xFFFF80+e.Reg1:X6}"
        };
    }
    private static string BitTarget(ref ICacheEntry e)=>e.Index switch
    {
        OpIndexes.ASM_JCLR or OpIndexes.ASM_JSET or OpIndexes.ASM_JSCLR or OpIndexes.ASM_JSSET=>$",${e.Reg2:X6}",
        OpIndexes.ASM_BRCLR or OpIndexes.ASM_BRSET or OpIndexes.ASM_BSCLR or OpIndexes.ASM_BSSET=>","+Relative(e.Reg2),_=>""
    };
    private static string ControlMove(ref ICacheEntry e,uint extension)
    {
        string space=(e.Reg3&0x40)==0?"X":"Y";bool toControl=(e.Reg3&0x8000)!=0;
        return e.Form switch
        {
            0 or 1=>$"#${e.Reg1:X6},{RegisterName(e.Reg0)}",
            2=>Transfer(toControl,Memory(space,e.Reg1,extension),RegisterName(e.Reg0)),
            3=>Transfer(toControl,$"{space}:${e.Reg1:X2}",RegisterName(e.Reg0)),
            _=>Transfer(toControl,RegisterName(e.Reg1),RegisterName(e.Reg0))
        };
    }
    private static string PeripheralMove(ref ICacheEntry e,uint extension)
    {
        uint op=e.Reg3;bool toPeripheral=(op&(e.Form==7?0x4000u:0x8000u))!=0;
        uint address=e.Form switch{3 or 4 or 7=>0xFFFF80+(op&63),5 or 6=>0xFFFF80+((op>>1)&32)+(op&31),_=>0xFFFFC0+(op&63)};
        bool y=e.Form switch{3 or 5=>false,4 or 6=>true,7=>(op&0x40)!=0,_=>(op&0x10000)!=0};
        string other=e.Form is 0 or 5 or 6?RegisterName(e.Reg0):Memory(e.Form is 1 or 7?"P":(op&0x40)==0?"X":"Y",e.Reg0,extension);
        return Transfer(!toPeripheral,$"{(y?"Y":"X")}:${address:X6}",other);
    }
    private static string MixedMultiply(ref ICacheEntry e)
    {
        uint mode=e.Reg2&3;string signs=e.Index==OpIndexes.ASM_DMAC?mode==0?"SS":mode==2?"SU":"UU":mode==0?"SU":"UU";
        return $"{Instructions[e.Index].Instruction}{signs} {((e.Reg2&4)!=0?"-":"")}{RegisterName(PairFirstNames[e.Reg1])},{RegisterName(PairSecondNames[e.Reg1])},{RegisterName(14+e.Reg0)}";
    }
    // Reg0 of the parallel instructions: accumulator, kind of source, source registers, sign.
    private static string AluOperands(ref ICacheEntry e)
    {
        string accumulator=(e.Reg0&1)==0?"A":"B";uint source=e.Reg0>>8&255;
        return e.Index switch
        {
            OpIndexes.ASM_MOVE=>"",OpIndexes.ASM_MAX or OpIndexes.ASM_MAXM=>" A,B",
            OpIndexes.ASM_MPY or OpIndexes.ASM_MPYR or OpIndexes.ASM_MAC or OpIndexes.ASM_MACR=>$" {((e.Reg0&0x1000000)!=0?"-":"")}{RegisterName(source)},{RegisterName(e.Reg0>>16&255)},{accumulator}",
            OpIndexes.ASM_ABS or OpIndexes.ASM_ASL or OpIndexes.ASM_ASR or OpIndexes.ASM_CLR or OpIndexes.ASM_LSL or OpIndexes.ASM_LSR or OpIndexes.ASM_NEG or OpIndexes.ASM_NOT or OpIndexes.ASM_RND or OpIndexes.ASM_ROL or OpIndexes.ASM_ROR or OpIndexes.ASM_TST=>" "+accumulator,
            _=>$" {((e.Reg0&4)!=0?RegisterName(source):(e.Reg0&2)!=0?source==0?"X":"Y":source==0?"A":"B")},{accumulator}"
        };
    }
    private static string JumpAddress(ref ICacheEntry e) => e.Form==1?EffectiveAddress(e.Reg0):$"${e.Reg0:X6}";
    private static readonly uint[] ShiftRegisterNames=[0,0,A1,B1,X0,Y0,X1,Y1];
    private static readonly uint[] FieldRegisterNames=[0,0,A0,B0,X0,Y0,X1,Y1];
    private static readonly uint[] MulRegisterNames=[X0,Y0,X1,Y1];
    private static readonly uint[] ShiftMulRegisterNames=[Y1,X0,Y0,X1];
    private static readonly uint[] PairFirstNames=[X0,Y0,X1,Y1,X0,Y0,X1,Y1,X1,Y1,X0,Y0,Y1,X0,Y0,X1];
    private static readonly uint[] PairSecondNames=[X0,Y0,X0,Y0,Y1,X0,Y0,X1,X1,Y1,X1,Y1,X0,Y0,X1,Y1];
    private static readonly uint[] XMoveNames=[X0,X1,A,B];
    private static readonly uint[] YMoveNames=[Y0,Y1,A,B];
    private static readonly string[] LongNames=["A10","B10","X","Y","A","B","AB","BA"];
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
        3=>Transfer((e.Reg3&0x8000)!=0,(e.Reg3&0x4000)!=0?Memory((e.Reg3&0x80000)==0?"X":"Y",e.Reg2,extension):$"{((e.Reg3&0x80000)==0?"X":"Y")}:${e.Reg2:X2}",RegisterName(e.Reg1)),
        4=>EffectiveAddress(e.Reg3>>8&31),5=>DualMove(e.Reg1),
        6=>$"{Transfer((e.Reg1&128)!=0,Memory("X",e.Reg1&63,extension),RegisterName(XMoveNames[e.Reg1>>10&3]))} {RegisterName(A+(e.Reg1>>9&1))},{RegisterName(Y0+(e.Reg1>>8&1))}",
        7=>$"{RegisterName(A+(e.Reg1>>11&1))},{RegisterName(X0+(e.Reg1>>10&1))} {Transfer((e.Reg1&128)!=0,Memory("Y",e.Reg1&63,extension),RegisterName(YMoveNames[e.Reg1>>8&3]))}",
        8=>$"{RegisterName(A+(e.Reg1>>8&1))},{Memory("X",e.Reg1&63,extension)} X0,{RegisterName(A+(e.Reg1>>8&1))}",
        9=>$"Y0,{RegisterName(A+(e.Reg1>>8&1))} {RegisterName(A+(e.Reg1>>8&1))},{Memory("Y",e.Reg1&63,extension)}",
        10=>Transfer((e.Reg1&128)!=0,(e.Reg1&64)!=0?Memory("L",e.Reg1&63,extension):$"L:${e.Reg1&63:X2}",LongNames[(e.Reg1>>9&4)|(e.Reg1>>8&3)]),
        11=>$"IF{Conditions[e.Reg1&15]}",12=>$"IF{Conditions[e.Reg1&15]}.U",_=>""
    };
    // Two moves at once: the Y one's address register is in the other half of R0-R7.
    private static string DualMove(uint move)
    {
        static string At(uint mode,uint r)=>EffectiveAddress((mode==0?4:mode)<<3|r);
        uint r=move&7;
        return Transfer((move&128)!=0,"X:"+At(move>>3&3,r),RegisterName(XMoveNames[move>>10&3]))+" "+
            Transfer((move&0x4000)!=0,"Y:"+At(move>>12&3,(move>>5&3)|((r^4)&4)),RegisterName(YMoveNames[move>>8&3]));
    }
}
