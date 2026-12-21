using System.Text;

namespace PX86
{
    public static unsafe partial class SH4
    {
        public static string SelfTest()
        {
            int count = 0;
            int failed = 0;
            StringBuilder output = new();
            for (int word = 0; word <= ushort.MaxValue; word++)
            {
                int index = Fetch((ushort)word, out byte form);
                if (index < 0)
                    continue;
                ICacheEntry instruction = default;
                FetchRegs((ushort)word, index, form, &instruction);
                AssemblyForm entry = Instructions[index].Syntaxes[form];
                string syntax = Disassemble((ushort)word);
                uint assembled = Assemble(syntax);
                count++;
                if (assembled != word || ((uint)word & entry.u32Mask) != entry.u32Value ||
                    instruction.Index != index || instruction.Form != form || instruction.Width != 2)
                {
                    failed++;
                    output.AppendLine($"{word:X4}: {syntax} -> {assembled:X4}");
                }
            }
            output.AppendLine($"SH4: {count - failed}/{count} encodings passed; {failed} failed.");
            return output.ToString();
        }
    }
}
