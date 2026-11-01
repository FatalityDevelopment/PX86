using System;
using System.Diagnostics;
namespace PX86
{
    public static unsafe partial class UPD96050
    {
        public static string SelfTest()
        {
            int tests = 0, wrong = 0, reversed = 0;
            for (uint kind = 0; kind < 3; kind++) for (uint a = 0; a < 16; a++) for (uint b = 0; b < 16; b++)
            {
                uint raw = kind == 0 ? (a << 16) | (b << 4) | 1u : kind == 1 ? (0x800000u | (0x100u << 13) | (a << 2) | b) : 0xC00000u | (a << 14) | b;
                int index = Fetch(raw); if (index < 0) continue;
                ICacheEntry entry = default; FetchRegs(raw, index, &entry);
                if (entry.Index != index || entry.Width != 3) wrong++;
                uint assembled = Assemble(Disassemble(raw));
                if (assembled == raw) reversed++; else wrong++;
                tests++;
            }
            const int SampleCount = 32768;
            uint[] data = new uint[SampleCount]; Random r = new Random(123456);
            for (int i = 0; i < SampleCount; i++) { uint x = (uint)r.Next(1 << 24); data[i] = x; }
            long checksum = 0, count = 0; Stopwatch watch = Stopwatch.StartNew();
            while (watch.ElapsedTicks < Stopwatch.Frequency * 5L)
                for (int i = 0; i < SampleCount; i++) { checksum += Fetch(data[i]); count++; }
            double speed = count / watch.Elapsed.TotalSeconds;
            watch.Restart(); count = 0; ICacheEntry cache = default;
            while (watch.ElapsedTicks < Stopwatch.Frequency * 5L)
                for (int i = 0; i < SampleCount; i++) { uint v = data[i]; int ix = Fetch(v); if (ix >= 0) checksum += FetchRegs(v, ix, &cache); count++; }
            double full = count / watch.Elapsed.TotalSeconds;
            return $"UPD96050: {tests} reference-pattern cases, {reversed} exact reversals, {wrong} mismatches.\nFetch: {Rate(speed)}\nFetch+FetchRegs: {Rate(full)}\nChecksum: {checksum}";
        }
        private static string Rate(double v) => v >= 1e9 ? (v/1e9).ToString("F2")+"B/s" : v >= 1e6 ? (v/1e6).ToString("F2")+"M/s" : (v/1e3).ToString("F2")+"K/s";
    }
}
