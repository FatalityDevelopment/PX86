using System;
using System.Diagnostics;
using System.Text;
namespace PX86
{
    public static unsafe partial class DSP16
    {
        private static volatile int BenchmarkSink;
        private static string Rate(double n) => n >= 1e9 ? (n / 1e9).ToString("F2") + "B/s" : n >= 1e6 ? (n / 1e6).ToString("F2") + "M/s" : n >= 1e3 ? (n / 1e3).ToString("F2") + "K/s" : n.ToString("F2") + "/s";
        public static string SelfTest()
        {
            StringBuilder report = new(); int exact = 0, mismatches = 0, legal = 0;
            ushort[] sample = new ushort[2];
            for (int opcode = 0; opcode < 65536; opcode++)
            {
                int index = Fetch((ushort)opcode); if (index < 0) continue;
                legal++; sample[0] = (ushort)opcode; sample[1] = 0x5632;
                ICacheEntry cache = default; int width = FetchRegs(sample, 0, index, &cache);
                string instruction = Disassemble(sample, 0); uint result = Assemble(instruction);
                uint original = (uint)opcode | (width > 1 ? (uint)sample[1] << 16 : 0);
                if (width < 1 || cache.Index != index || cache.Width != width || result != original)
                { mismatches++; if (mismatches <= 24) report.AppendLine($"0x{opcode:X4}: {instruction} -> 0x{result:X8}, expected 0x{original:X8}"); }
                else exact++;
            }
            report.Insert(0, $"DSP16: {legal} mapped 16-bit words, {exact} exact reversals, {mismatches} mismatches.\n");
            const int count = 32768; ushort[] words = new ushort[count + 2]; Random rnd = new(8341);
            for (int i = 0; i < count + 2; i++) words[i] = (ushort)rnd.Next(65536);
            long check = 0;
            for (int mode = 0; mode < 2; mode++)
            {
                long start = Stopwatch.GetTimestamp(), end = start + 5L * Stopwatch.Frequency, total = 0;
                ICacheEntry cache = default;
                do
                {
                    for (int i = 0; i < count; i++)
                    {
                        int index = Fetch(words[i]); check += index;
                        if (mode != 0 && index >= 0) check += FetchRegs(words, i, index, &cache);
                    }
                    total += count;
                } while (Stopwatch.GetTimestamp() < end);
                double elapsed = (Stopwatch.GetTimestamp() - start) / (double)Stopwatch.Frequency;
                report.AppendLine((mode == 0 ? "Fetch: " : "Fetch+FetchRegs: ") + Rate(total / elapsed));
            }
            BenchmarkSink = (int)check;
            return report.Append("Checksum: ").Append(check).ToString();
        }
    }
}
