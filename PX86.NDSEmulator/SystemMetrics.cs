using System.Text;
using System.Diagnostics;
using Hardware = PX86.NDSEmulator.HWController.HWController;
using ARM9Processor = PX86.NDSEmulator.ARM9.ARM9;
using ARM7Processor = PX86.NDSEmulator.ARM7.ARM7;

namespace PX86.NDSEmulator
{
    internal static unsafe class SystemMetrics
    {
        internal static volatile bool Enabled;
        private static double arm9Max, arm7Max;

        internal static void Reset()
        {
            arm9Max = arm7Max = 0;
        }

        internal static string Build(double seconds, double vbs, double fps, long count9, long count7,
            bool limited, ARM9Processor arm9, ARM7Processor arm7, Hardware hw,
            long ticks9, long ticks7, long ticksHW, long captureLines, long captureDispatches, long captureTicks,
            long captureBytes, long presentTicks)
        {
            double mips9 = count9 / seconds / 1_000_000.0;
            double mips7 = count7 / seconds / 1_000_000.0;
            arm9Max = Math.Max(arm9Max, mips9);
            arm7Max = Math.Max(arm7Max, mips7);
            StringBuilder text = new();
            text.AppendLine($"FPS Limiter: {(limited ? "ON" : "OFF")}");
            text.AppendLine($"VBS {vbs,6:0.0}");
            text.AppendLine($"FPS {fps,6:0.0}{MetricsOverlay.WindowLines}");
            text.AppendLine($"FRAME  {hw.ppu.Frames}");
            text.AppendLine();
            string selection = hw.cartridge.backup.Selection;
            text.AppendLine($"EEPROM: {hw.cartridge.backup.DeviceType}{(selection.Length == 0 ? string.Empty : $" ({selection})")}");
            text.AppendLine();
            text.AppendLine($"ARM9 {(arm9.Halted ? "HLT" : "RUN")} {mips9,7:0.00} / {arm9Max,7:0.00} MIPS");
            text.AppendLine($"ARM7 {(arm7.Halted ? "HLT" : "RUN")} {mips7,7:0.00} / {arm7Max,7:0.00} MIPS");
            double ms = 1000.0 / Stopwatch.Frequency / Math.Max(1.0, vbs * seconds);
            text.AppendLine();
            text.AppendLine("Host wall time per VBlank (ms)");
            text.AppendLine($" ARM9 {ticks9 * ms:0.00}  ARM7 {ticks7 * ms:0.00}  HW {ticksHW * ms:0.00}");
            text.AppendLine($" Capture wait {captureTicks * ms:0.00} (included in HW)");
            text.AppendLine($" Capture {captureLines / seconds:0.0} lines/s, {captureDispatches / seconds:0.0} dispatches/s");
            text.AppendLine($" Capture upload {captureBytes / seconds / 1048576:0.0} MiB/s");
            text.AppendLine($" Render thread {presentTicks * 1000.0 / Stopwatch.Frequency / Math.Max(1.0, fps * seconds):0.00} ms/present (wall)");
            return text.ToString();
        }

    }
}
