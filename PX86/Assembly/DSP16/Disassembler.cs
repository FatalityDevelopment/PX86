using System;
using System.Runtime.CompilerServices;
namespace PX86
{
    public static unsafe partial class DSP16
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Fetch(ushort opcode) => OpcodeTablePtr[opcode] - 1;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int FetchRegs(ushort[] execRAM, int offset, int index, ICacheEntry* icache)
        {
            if ((uint)index >= InstructionCount || icache == null || (uint)offset >= (uint)execRAM.Length) return INVALID;
            ushort word = execRAM[offset]; int width = WidthPtr[word];
            if (width == 0 || offset > execRAM.Length - width) return INVALID;
            icache->Index = (byte)index; icache->Width = (byte)width; icache->Opcode = word;
            icache->Raw0 = word; icache->Raw1 = width > 1 ? execRAM[offset + 1] : (ushort)0;
            icache->Immediate = width > 1 ? execRAM[offset + 1] : (ushort)(word & 255);
            icache->Reg0 = (uint)(word & 31); icache->Reg1 = (uint)((word >> 5) & 31);
            icache->Reg2 = (uint)((word >> 10) & 3);
            icache->OperandCount = 3;
            icache->ExtIndex = (byte)(word >= 0x3000 ? ExtensionPtr[(word & 0xF000) == 0x3000 ? word & 127 : word & 255] : 0);
            icache->Flags = (uint)(word & 0x7FF); icache->Reserved = 0;
            return width;
        }
        public static string Disassemble(ushort[] data, int offset)
        {
            if ((uint)offset >= (uint)data.Length) return "UNKNOWN";
            ushort word = data[offset]; int index = Fetch(word);
            if (index < 0) return "UNKNOWN";
            int width = WidthPtr[word];
            if (offset > data.Length - width) return "TRUNCATED";
            string text = Instructions[index].Instruction;
            if (width == 2) text += " #$" + word.ToString("X4") + ", #$" + data[offset + 1].ToString("X4");
            if (width == 1) text += " #$" + word.ToString("X4");
            return text;
        }
    }
}
