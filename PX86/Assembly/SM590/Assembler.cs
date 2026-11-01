using System;
using System.Globalization;
namespace PX86 {public static unsafe partial class SM590 {
 public static int InstrToIndex(string instruction)=>Array.BinarySearch(OpIndexes.Instr,instruction,StringComparer.OrdinalIgnoreCase);
 public static uint Assemble(string strInstruction) {
  if(string.IsNullOrWhiteSpace(strInstruction))return uint.MaxValue;
  string text=strInstruction.Trim();int pos=text.IndexOf(' ');
  string name=pos<0?text:text.Substring(0,pos);int ix=InstrToIndex(name);if(ix<0)return uint.MaxValue;
  uint value=0;if(pos>=0){string operand=text.Substring(pos+1).Trim().TrimStart('$');if(!uint.TryParse(operand,NumberStyles.HexNumber,CultureInfo.InvariantCulture,out value))return uint.MaxValue;}
  for(int op=0;op<256;op++) {
   if(OpcodeTable[op]!=ix)continue;
   int bits=OperandBits[op],width=WidthTable[op];
   if(width==2){if(value>0xFFFu||(value&0x300u)!=0)continue;
    uint candidate=(uint)(op&0xFC)|((value>>6)&3u)|((((value>>4)&0xC0u)|(value&0x3Fu))<<8);
    if(OpcodeTable[(int)(candidate&255)]==ix)return candidate;
    continue;
   }
   if(bits==0) {if(pos<0)return (uint)op;continue;}
   if(pos<0||value>=(1u<<bits)||(uint)(op&((1<<bits)-1))!=value)continue;
   return (uint)op;
  }
  return uint.MaxValue;
 }
} }
