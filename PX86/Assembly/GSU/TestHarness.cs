using System;
using System.Diagnostics;
namespace PX86
{
    public static unsafe partial class GSU
    {
        public static string SelfTest()
        {
            int errors = 0; int accepted = 0; int reversals = 0;
            byte[] stream = new byte[3];
            for (int b = 0; b < 2; b++) for (int alt = 0; alt < 4; alt++) for (int op = 0; op < 256; op++)
            {
                stream[0] = (byte)op; stream[1] = 0x42; stream[2] = 0x13;
                int ix = Fetch((byte)op, (byte)alt, (byte)b);
                if (ix < 0) continue;
                accepted++;
                ICacheEntry cache = default;
                if (FetchRegs(stream, 0, ix, (byte)alt, (byte)b, &cache) < 0 || cache.Index != ix || cache.Width < 1 || cache.Width > 3) { errors++; continue; }
                string s = Disassemble(stream, 0, (byte)alt, (byte)b);
                uint rebuilt = Assemble(s, (byte)alt, (byte)b);
                uint original = (uint)op | ((uint)stream[1] << 8) | ((uint)stream[2] << 16);
                uint mask = cache.Width == 1 ? 0xFFu : cache.Width == 2 ? 0xFFFFu : 0xFFFFFFu;
                if ((rebuilt & mask) == (original & mask)) reversals++;
                else errors++;
            }
            const int SampleCount = 32768;
            byte[] data = new byte[SampleCount * 3]; byte[] modes = new byte[SampleCount];
            Random random = new Random(76543);
            for (int i = 0; i < SampleCount; i++) { int k = i * 3; data[k] = (byte)random.Next(256); data[k+1] = (byte)random.Next(256); data[k+2] = (byte)random.Next(256); modes[i] = (byte)random.Next(8); }
            long sum = 0, iterations = 0;
            Stopwatch clock = Stopwatch.StartNew();
            while (clock.ElapsedTicks < Stopwatch.Frequency * 5L)
                for (int i = 0; i < SampleCount; i++) { byte mode = modes[i]; sum += Fetch(data[i*3], (byte)(mode & 3), (byte)(mode >> 2)); iterations++; }
            double fetch = iterations / clock.Elapsed.TotalSeconds;
            clock.Restart(); iterations = 0;
            ICacheEntry entry = default;
            while (clock.ElapsedTicks < Stopwatch.Frequency * 5L)
                for (int i = 0; i < SampleCount; i++) { byte mode = modes[i]; int ix = Fetch(data[i*3], (byte)(mode & 3), (byte)(mode >> 2)); if (ix >= 0) sum += FetchRegs(data, i*3, ix, (byte)(mode & 3), (byte)(mode >> 2), &entry); iterations++; }
            double full = iterations / clock.Elapsed.TotalSeconds;
            GC.KeepAlive(data);
            return $"GSU: {accepted} valid ALT/B opcode slots, {reversals} exact text reversals, {errors} mismatches.\nFetch: {Rate(fetch)}\nFetch+FetchRegs: {Rate(full)}\nChecksum: {sum}";
        }
        private static string Rate(double n) => n >= 1e9 ? (n/1e9).ToString("F2")+"B/s" : n >= 1e6 ? (n/1e6).ToString("F2")+"M/s" : (n/1e3).ToString("F2")+"K/s";
    }
}
