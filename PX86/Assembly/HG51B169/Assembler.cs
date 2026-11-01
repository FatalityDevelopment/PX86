using System;
using System.Globalization;
namespace PX86 {
    public static unsafe partial class HG51B169 {
        public static int InstrToIndex(string instruction) => Array.BinarySearch(OpIndexes.Instr, instruction, StringComparer.OrdinalIgnoreCase);
        public static uint Assemble(string strInstruction) {
            if (string.IsNullOrWhiteSpace(strInstruction)) return uint.MaxValue;
            string text = strInstruction.Trim(); int split = text.IndexOf(' ');
            if (split < 0) return uint.MaxValue;
            int ix = InstrToIndex(text.Substring(0, split));
            string value = text.Substring(split + 1).Trim().TrimStart('$');
            if (ix < 0 || !ushort.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort word)) return uint.MaxValue;
            return Fetch(word) == ix ? word : uint.MaxValue;
        }
    }
}
