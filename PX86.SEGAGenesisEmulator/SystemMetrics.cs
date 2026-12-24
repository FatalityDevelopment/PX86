using System.Diagnostics;
using System.Text;
using M68000Processor = PX86.SEGAGenesisEmulator.M68000.M68000;
using Z80Processor = PX86.SEGAGenesisEmulator.Z80.Z80;

namespace PX86.SEGAGenesisEmulator
{
    internal static unsafe class SystemMetrics
    {
        internal struct Phase
        {
            public double TotalLatency, MaxLatency, MaxTotalLatency;
            public long CyclesRan, MinCyclesRan, MaxCyclesRan;
        }

        internal static volatile bool Enabled;
        internal static Phase M68000, Z80, Hardware;
        private static double m68000Max, z80Max;
        private static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;

        internal static void Reset()
        {
            M68000 = Z80 = Hardware = default;
            m68000Max = z80Max = 0;
        }

        internal static long Mark(ref Phase phase, long cycles, long start)
        {
            long now = Stopwatch.GetTimestamp();
            double ms = (now - start) * MsPerTick;
            phase.TotalLatency += ms;
            phase.MaxLatency = Math.Max(phase.MaxLatency, ms);
            phase.MaxTotalLatency = Math.Max(phase.MaxTotalLatency, phase.TotalLatency);
            if (cycles > 0)
            {
                phase.CyclesRan = cycles;
                if (phase.MinCyclesRan == 0 || cycles < phase.MinCyclesRan)
                    phase.MinCyclesRan = cycles;
                phase.MaxCyclesRan = Math.Max(phase.MaxCyclesRan, cycles);
            }
            return now;
        }

        private static string Row(string name, ref Phase phase, bool cycles = false)
        {
            string text = $"{name,6} {phase.TotalLatency,7:0.0} / {phase.MaxLatency,6:0.0} / {phase.MaxTotalLatency,7:0.0}";
            if (cycles)
                text += $" | {phase.CyclesRan,5} / {phase.MinCyclesRan,5} < {phase.MaxCyclesRan,5}";
            phase.TotalLatency = 0;
            return text;
        }

        internal static string Build(double seconds, double vbs, double fps, ulong frames, long countM68000,
            long countZ80, bool limited, M68000Processor m68000, Z80Processor z80, bool z80Blocked)
        {
            double mipsM68000 = countM68000 / seconds / 1_000_000.0;
            double mipsZ80 = countZ80 / seconds / 1_000_000.0;
            m68000Max = Math.Max(m68000Max, mipsM68000);
            z80Max = Math.Max(z80Max, mipsZ80);
            StringBuilder text = new();
            text.AppendLine($"FPS Limiter: {(limited ? "ON" : "OFF")}");
            text.AppendLine($"VBS {vbs,6:0.0}");
            text.AppendLine($"FPS {fps,6:0.0}{MetricsOverlay.WindowLines}");
            text.AppendLine($"FRAME  {frames}");
            text.AppendLine();
            text.AppendLine($"M68000 {(m68000.Stopped ? "HLT" : "RUN")} {mipsM68000,7:0.00} / {m68000Max,7:0.00} MIPS");
            text.AppendLine($"   Z80 {(z80.Halted || z80Blocked ? "HLT" : "RUN")} {mipsZ80,7:0.00} / {z80Max,7:0.00} MIPS");
            text.AppendLine();
            text.AppendLine("       Latency  MaxTick  MaxTotal        Cycles");
            text.AppendLine(Row("m68000", ref M68000, true));
            text.AppendLine(Row("z80", ref Z80, true));
            text.AppendLine(Row("hw", ref Hardware));
            return text.ToString();
        }
    }
}
