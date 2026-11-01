using System;
using System.Runtime.CompilerServices;
namespace PX86
{
    public static unsafe partial class HG51B169
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Fetch(ushort opcode) { byte index = OpcodePtr[opcode]; return index == 255 ? -1 : index; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int FetchRegs(ushort word, int index, ICacheEntry* icache)
        {
            if (icache == null || (uint)index >= InstructionCount) return -1;
            icache->Index = (byte)index; icache->Width = 2;
            icache->Raw32 = word; icache->Op = (byte)(word >> 10);
            icache->Variant = (byte)((word >> 8) & 3);
            icache->Selector = (byte)((word >> 8) & 3);
            icache->Operand = (uint)(word & 255);
            icache->Register = icache->Operand;
            icache->Flags = (uint)((word >> 8) & 3);
            return 2;
        }
        public static string Disassemble(ushort word)
        {
            int ix = Fetch(word); if (ix < 0) return "illegal";
            return Instructions[ix].Instruction + " $" + word.ToString("X4");
        }
    }
}
