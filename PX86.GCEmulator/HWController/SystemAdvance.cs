using System.Diagnostics;

namespace PX86.GCEmulator.HWController
{
    public static partial class HWController
    {
        public static string LastError = string.Empty;

        public static int SystemAdvance(ulong cycles)
        {
            bool metrics = SystemMetrics.Enabled;
            long phase = metrics ? Stopwatch.GetTimestamp() : 0;
            DSPInterface.Advance(cycles);
            int result = DSPInterface.AdvanceAudio(cycles);
            if (result < 0)
            {
                LastError = DSPInterface.LastError;
                return result;
            }
            result = DI.Advance(cycles);
            if (result < 0)
            {
                LastError = DI.LastError;
                return result;
            }
            result = EXI.Advance(cycles);
            if (result < 0)
            {
                LastError = EXI.LastError;
                return result;
            }
            if (metrics) phase = SystemMetrics.Mark(ref SystemMetrics.Io, -1, phase);
            result = AI.Advance(cycles);
            if (result < 0) return result;
            SI.Advance(cycles);
            if (metrics) SystemMetrics.Mark(ref SystemMetrics.AiSi, -1, phase);
            return 0;
        }
    }
}
