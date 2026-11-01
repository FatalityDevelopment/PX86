using System;
using System.Diagnostics;
using System.Globalization;

namespace PX86
{
    public static unsafe partial class R3000A
    {
        private static volatile int BenchmarkSink;

        public static string SelfTest()
        {
            const int SampleCount = 32768;
            const int ValidCount = 28672;
            const int InvalidCount = 4096;
            uint[] instructions = new uint[SampleCount];
            int[] templates = new int[Instructions.Length];
            int templateCount = 0;
            Random random = new(0x30001);

            for (int i = 0; i < Instructions.Length; i++)
                if (Fetch(Instructions[i].u32Value) == i) templates[templateCount++] = i;
            if (templateCount == 0) return "R3000A: no valid instruction templates available for benchmarking.";

            int filled = 0;
            while (filled < ValidCount)
            {
                int index = templates[random.Next(templateCount)];
                AssemblyStruct instruction = Instructions[index];
                uint bits = ((uint)random.Next(65536) << 16) | (uint)random.Next(65536);
                uint word = instruction.u32Value | (bits & ~instruction.u32Mask);
                if (Fetch(word) == index) instructions[filled++] = word;
            }

            while (filled < ValidCount + InvalidCount)
            {
                uint word = ((uint)random.Next(65536) << 16) | (uint)random.Next(65536);
                if (Fetch(word) == -1) instructions[filled++] = word;
            }

            for (int i = SampleCount - 1; i > 0; i--)
            {
                int j = random.Next(i + 1);
                uint word = instructions[i];
                instructions[i] = instructions[j];
                instructions[j] = word;
            }

            ICacheEntry icache = default;
            ICacheEntry* cache = &icache;
            cache->iIndex = 0;
            int checksum = 0;

            for (int i = 0; i < SampleCount; i++)
            {
                int index = Fetch(instructions[i]);
                if (index >= 0)
                    checksum = unchecked(checksum + FetchRegs(instructions[i], index, cache, 0) + cache->Index + cache->Imm);
                else checksum = unchecked(checksum + index);
            }
            BenchmarkSink = checksum;

            long start = Stopwatch.GetTimestamp();
            long end = start + 5L * Stopwatch.Frequency;
            long operations = 0;
            checksum = 0;
            do
            {
                for (int i = 0; i < SampleCount; i++)
                    checksum = unchecked(checksum + Fetch(instructions[i]));
                operations += SampleCount;
            } while (Stopwatch.GetTimestamp() < end);
            double fetchRate = operations * (double)Stopwatch.Frequency / (Stopwatch.GetTimestamp() - start);
            BenchmarkSink = checksum;

            start = Stopwatch.GetTimestamp();
            end = start + 5L * Stopwatch.Frequency;
            operations = 0;
            checksum = 0;
            do
            {
                for (int i = 0; i < SampleCount; i++)
                {
                    uint word = instructions[i];
                    int index = Fetch(word);
                    if (index >= 0)
                        checksum = unchecked(checksum + FetchRegs(word, index, cache, 0) + cache->Index + cache->Imm);
                    else checksum = unchecked(checksum + index);
                }
                operations += SampleCount;
            } while (Stopwatch.GetTimestamp() < end);
            double decodeRate = operations * (double)Stopwatch.Frequency / (Stopwatch.GetTimestamp() - start);
            BenchmarkSink = checksum;

            return $"R3000A: Benchmark: {SampleCount} prefilled mixed cases (28672 valid, 4096 invalid), 5s per test.\nFetch: {FormatRate(fetchRate)}\nFetch+FetchRegs: {FormatRate(decodeRate)}";
        }

        private static string FormatRate(double value)
        {
            if (value >= 1000000000.0) return (value / 1000000000.0).ToString("F2", CultureInfo.InvariantCulture) + "B/s";
            if (value >= 1000000.0) return (value / 1000000.0).ToString("F2", CultureInfo.InvariantCulture) + "M/s";
            if (value >= 1000.0) return (value / 1000.0).ToString("F2", CultureInfo.InvariantCulture) + "K/s";
            return value.ToString("F2", CultureInfo.InvariantCulture) + "/s";
        }
    }
}
