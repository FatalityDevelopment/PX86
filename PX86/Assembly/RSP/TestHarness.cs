using System;
using System.Runtime.InteropServices;

namespace PX86
{
    public static unsafe partial class RSP
    {
        private static volatile int BenchmarkSink;
        private static string Throughput(double perSecond)
        {
            if (perSecond >= 1000000000.0) return (perSecond / 1000000000.0).ToString("F2") + "B/s";
            if (perSecond >= 1000000.0) return (perSecond / 1000000.0).ToString("F2") + "M/s";
            if (perSecond >= 1000.0) return (perSecond / 1000.0).ToString("F2") + "K/s";
            return perSecond.ToString("F2") + "/s";
        }

        public static string SelfTest()
        {
            int checkedCases = 0, wrongFetch = 0, wrongCache = 0, wrongText = 0;
            System.Text.StringBuilder result = new();
            (string Instruction, uint Word)[] reference = [
                ("ADD", 0x00000020u),
                ("VMULF", 0x4A000000u),
                ("VSUB", 0x4A000011u),
                ("LBV", 0xC8000000u),
                ("SBV", 0xE8000000u),
                ("MTC0", 0x40800000u),
                ("CFC2", 0x48400000u),
            ];
            foreach (var expected in reference)
            {
                int actual = Fetch(expected.Word);
                int wanted = InstrToIndex(expected.Instruction);
                if (actual != wanted) { wrongFetch++; result.AppendLine($"Reference {expected.Instruction} 0x{expected.Word:X8}: {actual}, expected {wanted}"); }
            }
            foreach (AssemblyForm form in TextForms)
            {
                uint word = form.Value;
                int index = Fetch(word);
                checkedCases++;
                if (index != form.Index) { wrongFetch++; if (wrongFetch <= 8) result.AppendLine($"Fetch 0x{word:X8}: {index}, expected {form.Index}"); continue; }
                ICacheEntry cache = default;
                if (FetchRegs(word, index, &cache, 0) != 4 || cache.Index != index || cache.Width != 4 || cache.Raw32 != word)
                { wrongCache++; if (wrongCache <= 8) result.AppendLine($"Cache 0x{word:X8} failure"); }
                string text = Disassemble(word);
                uint back = Assemble(text);
                if (back != word)
                { wrongText++; if (wrongText <= 8) result.AppendLine($"Text 0x{word:X8}: {text} -> 0x{back:X8}"); }
            }
            int generated = 0, rejected = 0, generatedText = 0, textAliases = 0;
            Random variants = new(0x753418);
            foreach (AssemblyForm form in TextForms)
            {
                for (int sample = 0; sample < 32; sample++)
                {
                    uint random = ((uint)variants.Next() << 1) ^ (uint)variants.Next();
                    uint variable = 0;
                    if (form.Syntax.Contains("{rs}") || form.Syntax.Contains("{base}")) variable |= 31u << 21;
                    if (form.Syntax.Contains("{rt}") || form.Syntax.Contains("{ft}") || form.Syntax.Contains("{vt}")) variable |= 31u << 16;
                    if (form.Syntax.Contains("{rd}") || form.Syntax.Contains("{fs}") || form.Syntax.Contains("{vs}")) variable |= 31u << 11;
                    if (form.Syntax.Contains("{fd}") || form.Syntax.Contains("{vd}") || form.Syntax.Contains("{sa}")) variable |= 31u << 6;
                    if (form.Syntax.Contains("{imm}") || form.Syntax.Contains("{rel}")) variable |= 0xFFFFu;
                    if (form.Syntax.Contains("{target}")) variable |= 0x03FFFFFFu;
                    if (form.Syntax.Contains("{ve}")) variable |= 15u << (form.Kind == 2 ? 7 : 21);
                    if (form.Syntax.Contains("{vo}")) variable |= 127u;
                    uint word = form.Value | (random & variable & ~form.Mask);
                    int index = Fetch(word);
                    if (index != form.Index) { rejected++; continue; }
                    generated++;
                    ICacheEntry decoded = default;
                    uint baseAddress = 0x80001234u;
                    if (FetchRegs(word, index, &decoded, baseAddress) != 4 || decoded.Index != index || decoded.Width != 4 || decoded.Raw32 != word ||
                        decoded.PC != baseAddress || decoded.Rs != ((word >> 21) & 31) || decoded.Rt != ((word >> 16) & 31) ||
                        decoded.Rd != ((word >> 11) & 31) || decoded.Sa != ((word >> 6) & 31) || decoded.uImm != (ushort)word ||
                        decoded.Target != (word & 0x03FFFFFFu) || decoded.VectorOffset != unchecked((sbyte)((int)(word << 25) >> 25)))
                    {
                        wrongCache++;
                        if (wrongCache <= 12) result.AppendLine($"Generated cache 0x{word:X8} mismatch");
                    }
                    string assembly = Disassemble(word);
                    if (assembly == "illegal") { wrongText++; if (wrongText <= 12) result.AppendLine($"Generated text 0x{word:X8} missing"); continue; }
                    uint encoded = Assemble(assembly);
                    if (encoded == word) generatedText++;
                    else if (encoded != uint.MaxValue && Fetch(encoded) == index && Disassemble(encoded) == assembly) textAliases++;
                    else { wrongText++; if (wrongText <= 12) result.AppendLine($"Generated text 0x{word:X8}: {assembly} -> 0x{encoded:X8}"); }
                }
            }
            result.AppendLine($"Expanded: {generated} register/immediate variations, {rejected} encodings skipped by Fetch, {generatedText} exact text reversals, {textAliases} aliases, {wrongCache} cache mismatches, {wrongText} text mismatches.");
            result.Insert(0, $"RSP: {checkedCases} reference encodings, {wrongFetch} fetch mismatches, {wrongCache} cache mismatches, {wrongText} assembly reversals.\n");

            const int count = 32768;
            uint[] words = new uint[count];
            Random rng = new(0x621137);
            for (int i = 0; i < count; i++)
            {
                if ((i & 7) == 0) words[i] = 0x4C000000u;
                else
                {
                    AssemblyForm f = TextForms[rng.Next(TextForms.Length)];
                    uint random = ((uint)rng.Next() << 1) ^ (uint)rng.Next();
                    words[i] = f.Value | (random & ~f.Mask);
                }
            }
            int check = 0;
            double frequency = System.Diagnostics.Stopwatch.Frequency;
            long span = System.Diagnostics.Stopwatch.Frequency * 5L;
            long start = System.Diagnostics.Stopwatch.GetTimestamp(), end = start + span;
            long iterations = 0;
            int cursor = 0;
            while (System.Diagnostics.Stopwatch.GetTimestamp() < end)
            {
                for (int j = 0; j < 256; j++)
                {
                    check += Fetch(words[cursor++ & (count - 1)]);
                }
                iterations += 256;
            }
            long elapsed = System.Diagnostics.Stopwatch.GetTimestamp() - start;
            result.AppendLine($"Fetch: {Throughput(iterations * frequency / elapsed)}");
            BenchmarkSink = check;

            cursor = 0; iterations = 0; check = 0;
            ICacheEntry icache = default;
            start = System.Diagnostics.Stopwatch.GetTimestamp(); end = start + span;
            while (System.Diagnostics.Stopwatch.GetTimestamp() < end)
            {
                for (int j = 0; j < 256; j++)
                {
                    uint word = words[cursor++ & (count - 1)];
                    int index = Fetch(word);
                    if (index >= 0) { FetchRegs(word, index, &icache, 0); check += icache.Index; }
                    else check--;
                }
                iterations += 256;
            }
            elapsed = System.Diagnostics.Stopwatch.GetTimestamp() - start;
            BenchmarkSink = check;
            result.AppendLine($"Fetch+FetchRegs: {Throughput(iterations * frequency / elapsed)}");
            return result.ToString();
        }
    }
}
