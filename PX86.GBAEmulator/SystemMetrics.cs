using System.Text;

namespace PX86.GBAEmulator
{
    internal static class SystemMetrics
    {
        internal static volatile bool Enabled;
        private static double cpuMax;

        internal static void Reset() => cpuMax = 0;

        internal static string Build(double vbs, double fps, ulong frames, bool limited, bool halted, double speed)
        {
            cpuMax = Math.Max(cpuMax, speed);
            StringBuilder text = new();
            text.AppendLine($"FPS Limiter: {(limited ? "ON" : "OFF")}");
            text.AppendLine($"VBS {vbs,6:0.0}");
            text.AppendLine($"FPS {fps,6:0.0}{MetricsOverlay.WindowLines}");
            text.AppendLine($"FRAME  {frames}");
            text.AppendLine();
            text.AppendLine($"ARM7TDMI {(halted ? "HLT" : "RUN")} {speed,7:0.00} / {cpuMax,7:0.00} MHz");
            return text.ToString();
        }
    }
}
