using System.Text;

namespace PX86.SNESEmulator
{
    internal static class SystemMetrics
    {
        internal static volatile bool Enabled;
        private static double scpuMax, smpMax;

        internal static void Reset() => scpuMax = smpMax = 0;

        internal static string Build(double vbs, double fps, ulong frames, bool limited, bool scpuHalted, double scpuSpeed, bool smpHalted, double smpSpeed)
        {
            scpuMax = Math.Max(scpuMax, scpuSpeed);
            smpMax = Math.Max(smpMax, smpSpeed);
            StringBuilder text = new();
            text.AppendLine($"FPS Limiter: {(limited ? "ON" : "OFF")}");
            text.AppendLine($"VBS {vbs,6:0.0}");
            text.AppendLine($"FPS {fps,6:0.0}{MetricsOverlay.WindowLines}");
            text.AppendLine($"FRAME  {frames}");
            text.AppendLine();
            text.AppendLine($"S-CPU {(scpuHalted ? "HLT" : "RUN")} {scpuSpeed,7:0.00} / {scpuMax,7:0.00} MHz");
            text.AppendLine($"S-SMP {(smpHalted ? "HLT" : "RUN")} {smpSpeed,7:0.00} / {smpMax,7:0.00} MHz");
            return text.ToString();
        }
    }
}
