using System;
using System.Diagnostics;
using System.Text;
namespace PX86
{
    public static unsafe partial class Gekko
    {
        private static volatile int BenchmarkSink;
        private static string Rate(double n) => n >= 1e9 ? (n / 1e9).ToString("F2") + "B/s" : n >= 1e6 ? (n / 1e6).ToString("F2") + "M/s" : n >= 1e3 ? (n / 1e3).ToString("F2") + "K/s" : n.ToString("F2") + "/s";
        public static string SelfTest()
        {
            StringBuilder text = new(); int fetchErrors = 0, cacheErrors = 0, reversals = 0, textErrors = 0;
            foreach (AssemblyForm f in TextForms)
            {
                int index = Fetch(f.Value); ICacheEntry cache = default;
                if (index != f.Index) { fetchErrors++; text.AppendLine($"Fetch 0x{f.Value:X8}: {index} != {f.Index}"); continue; }
                if (FetchRegs(f.Value, index, &cache) != 4 || cache.Index != index || cache.Raw32 != f.Value || cache.Width != 4) cacheErrors++;
                string disassembled = Disassemble(f.Value); uint encoded = Assemble(disassembled);
                if (encoded == f.Value) reversals++;
                else { textErrors++; if (textErrors <= 40) text.AppendLine($"Text 0x{f.Value:X8}: {disassembled} -> 0x{encoded:X8}"); }
            }
            (string Name, uint Word)[] references = [
                ("ADDI", 0x38630001u),
                ("LWZ", 0x80640004u),
                ("STW", 0x90640004u),
                ("B", 0x48000004u),
                ("OR", 0x7C632378u),
                ("ADD", 0x7C632214u),
                ("FADD", 0xFC22182Au),
                ("PSQ_L", 0xE0030000u),
                ("PSQ_ST", 0xF0030000u),
            ];
            int external = 0;
            foreach (var item in references)
            {
                int got = Fetch(item.Word), expected = InstrToIndex(item.Name);
                if (got != expected) { fetchErrors++; text.AppendLine($"Reference {item.Name}: 0x{item.Word:X8}, got index {got}, expected {expected}"); }
                else external++;
            }
            (string Name, uint Word, string Text)[] textReferences = [
                ("CMPI", 0x2D04007Bu, "CMPI 2, r4, #$007B"),
                ("CMPLI", 0x2985FFFFu, "CMPLI 3, r5, #$FFFF"),
                ("CMP", 0x7E063800u, "CMP 4, r6, r7"),
                ("CMPL", 0x7E884840u, "CMPL 5, r8, r9"),
                ("MCRF", 0x4D0C0000u, "MCRF 2, 3"),
                ("FCMPU", 0xFD032000u, "FCMPU 2, f3, f4"),
                ("FCMPO", 0xFC853040u, "FCMPO 1, f5, f6"),
                ("B", 0x48000000u, "B #$0000000"),
                ("B", 0x4BFFFFF1u, "BL #$3FFFFF0"),
                ("BCLR", 0x4E800020u, "BCLR 20, 0"),
                ("AND", 0x7C832839u, "AND. r3, r4, r5"),
                ("ADD", 0x7C642E15u, "ADDO. r3, r4, r5"),
                ("RLWINM", 0x5483103Au, "RLWINM r3, r4, 2, 0, 29"),
                ("FMADD", 0xFC22193Au, "FMADD f1, f2, f4, f3"),
                ("MFSPR", 0x7C6802A6u, "MFSPR r3, 8"),
            ];
            int exactTextReferences = 0;
            foreach (var item in textReferences)
            {
                string decoded = Disassemble(item.Word);
                uint encoded = Assemble(item.Text);
                if (Fetch(item.Word) == InstrToIndex(item.Name) && decoded == item.Text && encoded == item.Word) exactTextReferences++;
                else { textErrors++; text.AppendLine($"Text reference 0x{item.Word:X8}: {decoded} -> 0x{encoded:X8}, expected {item.Text}"); }
            }
            text.AppendLine($"Independent text references: {exactTextReferences}/{textReferences.Length} exact.");
            text.Insert(0, $"Gekko: {TextForms.Length} defined encoding forms, {reversals} exact text reversals, {external}/{references.Length} fixed references, {fetchErrors} fetch mismatches, {cacheErrors} cache mismatches, {textErrors} text mismatches.\n");
            const int count = 32768; uint[] samples = new uint[count]; Random rnd = new(92471);
            for (int i = 0; i < count; i++) samples[i] = (i & 7) == 0 ? (uint)rnd.Next() : TextForms[rnd.Next(TextForms.Length)].Value | ((uint)rnd.Next(32) << 21);
            long check = 0;
            for (int mode = 0; mode < 2; mode++)
            {
                long start = Stopwatch.GetTimestamp(), end = start + 5L * Stopwatch.Frequency, total = 0;
                ICacheEntry cache = default;
                do
                {
                    for (int i = 0; i < count; i++) { int index = Fetch(samples[i]); check += index; if (mode != 0 && index >= 0) check += FetchRegs(samples[i], index, &cache); }
                    total += count;
                } while (Stopwatch.GetTimestamp() < end);
                double elapsed = (Stopwatch.GetTimestamp() - start) / (double)Stopwatch.Frequency;
                text.AppendLine((mode == 0 ? "Fetch: " : "Fetch+FetchRegs: ") + Rate(total / elapsed));
            }
            BenchmarkSink = (int)check;
            return text.Append("Checksum: ").Append(check).ToString();
        }
    }
}
