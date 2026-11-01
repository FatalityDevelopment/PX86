using System;
using System.Globalization;

namespace PX86
{
    public static unsafe partial class SM5K
    {
        public static int InstrToIndex(string instruction) => instruction == null ? -1 : Array.BinarySearch(OpIndexes.Instr, instruction, StringComparer.OrdinalIgnoreCase);

        public static uint Assemble(string strInstruction)
        {
            if (string.IsNullOrWhiteSpace(strInstruction)) return uint.MaxValue;
            string text = strInstruction.Trim();
            int pos = text.IndexOf(' ');
            int index = InstrToIndex(pos < 0 ? text : text.Substring(0, pos));
            if (index < 0) return uint.MaxValue;
            if (index == OpIndexes.ASM_TT1 || index == OpIndexes.ASM_TT2 || index == OpIndexes.ASM_DR || index == OpIndexes.ASM_TSF)
            {
                if (pos >= 0) return uint.MaxValue;
                for (int extension = 0; extension < 256; extension++) if (PrefixTable[extension] == index) return 0x69u | ((uint)extension << 8);
                return uint.MaxValue;
            }
            if (index == OpIndexes.ASM_LAP1 || index == OpIndexes.ASM_LAP2)
            {
                if (pos < 0) return uint.MaxValue;
                string extensionOperand = text.Substring(pos + 1).Trim();
                if (!extensionOperand.StartsWith("$", StringComparison.Ordinal) || !uint.TryParse(extensionOperand.Substring(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint extensionValue) || extensionValue > 1) return uint.MaxValue;
                for (int extension = 0; extension < 256; extension++) if (PrefixTable[extension] == index && (extension & 1) == (int)extensionValue) return 0x69u | ((uint)extension << 8);
                return uint.MaxValue;
            }

            uint value = 0;
            if (pos >= 0)
            {
                string operand = text.Substring(pos + 1).Trim();
                if (!operand.StartsWith("$", StringComparison.Ordinal)) return uint.MaxValue;
                if (!uint.TryParse(operand.Substring(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value)) return uint.MaxValue;
            }
            for (int opcode = 0; opcode < 256; opcode++)
            {
                if (OpcodeTable[opcode] != index) continue;
                DecodeEntry entry = DecodeTable[opcode];
                if (entry.Bits == 0) { if (pos < 0) return (uint)opcode; continue; }
                if (pos < 0 || value >= (1u << entry.Bits)) continue;
                if (entry.Width == 2)
                {
                    if ((value >> 8) != (uint)(opcode & 7)) continue;
                    return (uint)opcode | ((value & 255u) << 8);
                }
                uint result = (uint)(opcode & entry.Mask) << entry.Shift;
                if (result == value) return (uint)opcode;
            }
            return uint.MaxValue;
        }
    }
}
