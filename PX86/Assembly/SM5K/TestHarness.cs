using System;
using System.Diagnostics;
using System.Text;

namespace PX86
{
    public static unsafe partial class SM5K
    {
        private static readonly byte[][] ReferenceBytes = [
            [0x00],
            [0x01],
            [0x0F],
            [0x1F],
            [0x20],
            [0x3A],
            [0x40],
            [0x47],
            [0x4E],
            [0x51],
            [0x5D],
            [0x60],
            [0x65],
            [0x68],
            [0x69, 0x01],
            [0x69, 0x02],
            [0x69, 0x03],
            [0x69, 0x04],
            [0x69, 0x10],
            [0x69, 0x11],
            [0x69, 0x12],
            [0x69, 0x13],
            [0x6A],
            [0x76],
            [0x7F],
            [0x80],
            [0xBF],
            [0xC5],
            [0xDF],
            [0xE2, 0xBC],
            [0xF4, 0x56]
        ];
        private static readonly string[] ReferenceInstructions = [
            "NOP",
            "ADX $1",
            "ADX $F",
            "LAX $F",
            "LBLX $0",
            "LBMX $A",
            "RM $0",
            "SM $3",
            "TPB $2",
            "LDA $1",
            "EXCD $1",
            "RC",
            "ATX",
            "EX",
            "TT2",
            "TT1",
            "DR",
            "TSF",
            "LAP1 $0",
            "LAP1 $1",
            "LAP2 $0",
            "LAP2 $1",
            "PAT",
            "STOP",
            "RTNI",
            "TR $00",
            "TR $3F",
            "TRS $0A",
            "TRS $3E",
            "TL $2BC",
            "CALL $456"
        ];

        public static string SelfTest()
        {
            int exact = 0, reference = 0, mismatches = 0;
            StringBuilder errors = new StringBuilder();
            for (int n = 0; n < ReferenceBytes.Length; n++)
            {
                byte[] bytes = ReferenceBytes[n];
                uint expected = (uint)bytes[0] | (uint)(bytes.Length > 1 ? bytes[1] << 8 : 0);
                string text = Disassemble(bytes, 0);
                uint encoded = Assemble(ReferenceInstructions[n]);
                if (text == ReferenceInstructions[n] && encoded == expected) reference++;
                else { mismatches++; errors.AppendLine($"Reference {n}: {ReferenceInstructions[n]} | disassembled '{text}', assembled 0x{encoded:X4}, expected 0x{expected:X4}"); }
            }
            byte[] instruction = new byte[2];
            for (int opcode = 0; opcode < 256; opcode++)
            {
                if (OpcodeTable[opcode] == 255) continue;
                for (int pattern = 0; pattern < 3; pattern++)
                {
                    instruction[0] = (byte)opcode;
                    instruction[1] = pattern == 0 ? (byte)0 : pattern == 1 ? (byte)0x55 : (byte)0xFF;
                    int index = Fetch(instruction, 0);
                    ICacheEntry cache = default;
                    int decoded = index >= 0 ? FetchRegs(instruction, 0, index, &cache) : -1;
                    uint target = (uint)opcode | (uint)(DecodeTable[opcode].Width == 2 ? instruction[1] << 8 : 0);
                    string text = Disassemble(instruction, 0);
                    uint reversed = Assemble(text);
                    if (index >= 0 && decoded == DecodeTable[opcode].Width && cache.Index == index && cache.Width == decoded && reversed == target) exact++;
                    else { mismatches++; if (mismatches <= 30) errors.AppendLine($"Opcode {opcode:X2}: '{text}' => {reversed:X4}, expected {target:X4}, index {index}, width {decoded}"); }
                }
            }
            for (int extension = 0; extension < 256; extension++)
            {
                if (PrefixTable[extension] == 255) continue;
                instruction[0] = 0x69; instruction[1] = (byte)extension;
                int index = Fetch(instruction, 0); ICacheEntry cache = default;
                string text = Disassemble(instruction, 0);
                uint target = (uint)0x69 | ((uint)extension << 8);
                if (index >= 0 && FetchRegs(instruction, 0, index, &cache) == 2 && Assemble(text) == target) exact++;
                else { mismatches++; errors.AppendLine($"Prefix 69 {extension:X2}: '{text}' failed"); }
            }
            byte[] truncated = [0xF0]; byte[] invalid = [0x69, 0x00];
            if (Fetch(invalid, 0) != -1) { mismatches++; errors.AppendLine("Invalid prefix 69 00 was accepted"); }
            byte[] reserved = [0xE8, 0xFF];
            if (Fetch(reserved, 0) != -1) { mismatches++; errors.AppendLine("Reserved opcode E8 was accepted"); }
            ICacheEntry truncatedCache = default;
            if (FetchRegs(truncated, 0, Fetch(truncated, 0), &truncatedCache) != -1) { mismatches++; errors.AppendLine("Truncated two-byte instruction was accepted"); }

            const int N = 32768;
            byte[] sampleBytes = new byte[N * 2 + 1];
            int[] offsets = new int[N];
            Random random = new Random(0x5A5B);
            for (int n = 0; n < N; n++)
            {
                int offset = n * 2;
                offsets[n] = offset;
                if (n < 4096) { sampleBytes[offset] = 0x69; sampleBytes[offset + 1] = 0xFF; }
                else if (n < 8192) { offsets[n] = N * 2; }
                else { byte op; do { op = (byte)random.Next(256); } while (op == 0x69); sampleBytes[offset] = op; sampleBytes[offset + 1] = (byte)random.Next(256); }
            }
            sampleBytes[N * 2] = 0xF5;
            for (int n = N - 1; n > 0; n--) { int other = random.Next(n + 1); (offsets[n], offsets[other]) = (offsets[other], offsets[n]); }
            long sum = 0, count = 0;
            Stopwatch watch = Stopwatch.StartNew();
            while (watch.ElapsedTicks < Stopwatch.Frequency * 5L)
                for (int n = 0; n < N; n++) { sum += Fetch(sampleBytes, offsets[n]); count++; }
            double fetchRate = count / watch.Elapsed.TotalSeconds;
            ICacheEntry icache = default;
            watch.Restart(); count = 0;
            while (watch.ElapsedTicks < Stopwatch.Frequency * 5L)
                for (int n = 0; n < N; n++) { int at = offsets[n]; int index = Fetch(sampleBytes, at); if (index >= 0) sum += FetchRegs(sampleBytes, at, index, &icache); count++; }
            double decodeRate = count / watch.Elapsed.TotalSeconds;
            return $"SM5K: {exact} exact opcode round-trips, {reference}/{ReferenceBytes.Length} independent reference encodings, {mismatches} mismatches.\n" + errors +
                $"Benchmark: {N} prefilled mixed cases (24576 valid, 4096 invalid prefix, 4096 truncated), 5s per test.\nFetch: {Rate(fetchRate)}\nFetch+FetchRegs: {Rate(decodeRate)}\nChecksum: {sum}";
        }

        private static string Rate(double count) => count >= 1e9 ? (count / 1e9).ToString("F2") + "B/s" : count >= 1e6 ? (count / 1e6).ToString("F2") + "M/s" : (count / 1e3).ToString("F2") + "K/s";
    }
}
