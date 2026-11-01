using System;
using System.Runtime.CompilerServices;

namespace PX86
{
    public static unsafe partial class SM5K
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Fetch(byte[] execRAM, int offset)
        {
            if (execRAM == null || (uint)offset >= (uint)execRAM.Length) return -1;
            byte opcode = execRAM[offset];
            if (opcode == 0x69)
            {
                if ((uint)(offset + 1) >= (uint)execRAM.Length) return -1;
                int extension = PrefixPtr[execRAM[offset + 1]];
                return extension == 255 ? -1 : extension;
            }
            int index = OpcodePtr[opcode];
            return index == 255 ? -1 : index;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int FetchRegs(byte[] execRAM, int offset, int index, ICacheEntry* icache)
        {
            if (execRAM == null || icache == null || (uint)index >= InstructionCount || (uint)offset >= (uint)execRAM.Length) return -1;
            fixed (byte* ram = execRAM)
            {
                byte opcode = ram[offset];
                bool prefixed = opcode == 0x69;
                if (prefixed && offset >= execRAM.Length - 1) return -1;
                DecodeEntry* entry = prefixed ? PrefixDecodePtr + ram[offset + 1] : DecodePtr + opcode;
                int width = entry->Width;
                if (offset > execRAM.Length - width) return -1;
                icache->Index = (byte)index;
                icache->Opcode = opcode;
                icache->Bits = entry->Bits;
                icache->Reserved = 0;
                icache->Width = width;
                uint raw = opcode;
                if (width > 1) raw |= (uint)ram[offset + 1] << 8;
                if (width > 2) raw |= (uint)ram[offset + 2] << 16;
                if (width > 3) raw |= (uint)ram[offset + 3] << 24;
                icache->Raw32 = raw;
                icache->Flags = entry->Flags;
                uint immediate = (uint)((prefixed ? ram[offset + 1] : opcode) & entry->Mask) << entry->Shift;
                if (width == 2 && !prefixed) immediate |= ram[offset + 1];
                icache->Immediate = immediate;
                return width;
            }
        }

        public static string Disassemble(byte[] execRAM, int offset)
        {
            int index = Fetch(execRAM, offset);
            if (index < 0) return "illegal";
            ICacheEntry cache = default;
            if (FetchRegs(execRAM, offset, index, &cache) < 0) return "truncated";
            string instruction = Instructions[index].Instruction;
            if (cache.Bits == 0) return instruction;
            return instruction + " $" + cache.Immediate.ToString(cache.Bits <= 4 ? "X1" : cache.Bits <= 8 ? "X2" : "X3");
        }
    }
}
