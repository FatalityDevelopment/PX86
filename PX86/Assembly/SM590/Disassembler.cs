using System;
using System.Runtime.CompilerServices;
namespace PX86 { public static unsafe partial class SM590 {
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Fetch(byte opcode) { byte ix=OpcodePtr[opcode];return ix==255?-1:ix; }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int FetchRegs(byte[] execRAM,int offset,int index,ICacheEntry* icache) {
        if(execRAM==null||icache==null||(uint)index>=InstructionCount||(uint)offset>=(uint)execRAM.Length) return -1;
        byte op=execRAM[offset];int width=WidthPtr[op];if(width==0||offset>execRAM.Length-width)return -1;
        icache->Index=(byte)index;icache->Opcode=op;icache->Width=width;
        icache->Raw32=width==2?(uint)(op|(execRAM[offset+1]<<8)):op;
        icache->Bits=BitsPtr[op];icache->Reserved=0;icache->Flags=0;
        uint operand=(uint)(op & ((1 << (icache->Bits & 7))-1));
        if(width==2) { uint second=execRAM[offset+1];operand=((second<<4)&0xC00u)|((operand<<6)&0x3C0u)|(second&0x3Fu); }
        icache->Immediate=operand;return width;
    }
    public static string Disassemble(byte[] execRAM,int offset) {
        if(execRAM==null||(uint)offset>=(uint)execRAM.Length)return "illegal";
        int ix=Fetch(execRAM[offset]);if(ix<0)return "illegal";
        ICacheEntry cache=default;if(FetchRegs(execRAM,offset,ix,&cache)<0)return "truncated";
        string name=Instructions[ix].Instruction;
        if(cache.Bits==0)return name;
        return name+" $"+cache.Immediate.ToString(cache.Width==2?"X3":cache.Bits<=4?"X1":"X2");
    }
} }
