using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;

namespace PX86
{
    public static unsafe partial class GTE
    {
        private static volatile int BenchmarkSink;
        private static string Rate(double n) => n >= 1e9 ? (n / 1e9).ToString("F2") + "B/s" : n >= 1e6 ? (n / 1e6).ToString("F2") + "M/s" : n >= 1e3 ? (n / 1e3).ToString("F2") + "K/s" : n.ToString("F2") + "/s";
        public static string SelfTest()
        {
            StringBuilder report = new(); int exact = 0, errors = 0;
            for (int op = 0; op < 64; op++)
            {
                if (CommandTable[op] == 0) continue;
                uint word = 0x4A000000u | (uint)op;
                int index = Fetch(word); ICacheEntry entry = default;
                string asm = Disassemble(word); uint result = Assemble(asm);
                if (index != CommandTable[op] - 1 || FetchRegs(word, index, &entry) != 4 || entry.Index != index || result != word)
                { errors++; report.AppendLine($"Command 0x{word:X8}: {asm} -> 0x{result:X8}"); }
                else exact++;
            }
            uint[] references = [0x4A180001, 0x4A280030, 0x4B400006, 0x4A000012, 0x48081000, 0x48881000, 0xC8010004, 0xE8010004, 0x49000000, 0x49010000];
            foreach (uint word in references)
            {
                int index = Fetch(word);
                if (index < 0 || Assemble(Disassemble(word)) != word)
                { errors++; report.AppendLine($"Reference 0x{word:X8}: {Disassemble(word)} -> {Assemble(Disassemble(word)):X8}"); }
                else exact++;
            }
            report.Insert(0, $"GTE: {exact} exact reference reversals, {errors} mismatches.\n");
            const int count = 32768; uint[] samples = new uint[count]; Random rng = new(22364);
            for (int i = 0; i < count; i++) { int op = rng.Next(64); samples[i] = i % 5 == 0 ? (uint)rng.Next() : 0x4A000000u | (uint)op; }
            long checksum = 0;
            for (int mode = 0; mode < 2; mode++)
            {
                long iterations = 0; long start = Stopwatch.GetTimestamp(); long end = start + 5L * Stopwatch.Frequency;
                ICacheEntry entry = default;
                do
                {
                    for (int i = 0; i < count; i++)
                    {
                        int index = Fetch(samples[i]); checksum += index;
                        if (mode == 1 && index >= 0) checksum += FetchRegs(samples[i], index, &entry);
                    }
                    iterations += count;
                } while (Stopwatch.GetTimestamp() < end);
                double seconds = (Stopwatch.GetTimestamp() - start) / (double)Stopwatch.Frequency;
                report.AppendLine((mode == 0 ? "Fetch: " : "Fetch+FetchRegs: ") + Rate(iterations / seconds));
            }
            BenchmarkSink = (int)checksum;
            report.Append("Checksum: ").Append(checksum);
            return report.ToString();
        }
    }
}
