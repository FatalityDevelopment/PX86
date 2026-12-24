using System;
using PX86.PS2Emulator.HWController;
using PX86.PS2Emulator.Memory.HLE;
using PX86.PS2Emulator.VU.VU0;
using PX86.PS2Emulator.VU.VU1;
using JITx86 = PX86.PS2Emulator.EE.JITx86;

namespace PX86.PS2Emulator
{
    // The system metrics window (side panel "Metrics"): frame rates, the EE/IOP/VU rates
    // and status, recompiles, VIF/GIF traffic, and the emulation loop's per-slice phase
    // latencies. The loop times its phases only while the window is shown, so a hidden
    // window costs one branch per slice. Written by the emulation thread only.
    internal static unsafe class SystemMetrics
    {
        internal struct Phase
        {
            public double Latency;
            public double MaxLatency;
            public double TotalLatency;
            public double LastTotalLatency;
            public double MaxTotalLatency;
            public int CyclesRan;
            public int MinCyclesRan;
            public int MaxCyclesRan;
        }

        // Set from the side panel; read by the loop at each slice.
        internal static volatile bool Enabled;

        internal static Phase Ee, Vu0, Vu1, Iop, Spu2, Vif, Hw, Gs;
        // Cycles run since the last window, and the best second seen.
        internal static long EeCycles, IopCycles, Vu0Cycles, Vu1Cycles;
        private static double eeMax, iopMax, vu0Max, vu1Max;

        private static EE.EE? ee;
        private static IOP.IOP? iop;
        private static VU0? vu0;
        private static VU1? vu1;

        private static readonly double MsPerTick = 1000.0 / FastClock.Frequency;

        internal static void Link(EE.EE eeCpu, IOP.IOP iopCpu, VU0 unit0, VU1 unit1)
        {
            ee = eeCpu;
            iop = iopCpu;
            vu0 = unit0;
            vu1 = unit1;
        }

        // cyclesRan < 0: a phase with no cycle count of its own.
        internal static void Update(ref Phase phase, long cyclesRan, long ticks)
        {
            double ms = ticks * MsPerTick;
            if (cyclesRan > 0)
            {
                phase.CyclesRan = (int)cyclesRan;
                if (phase.CyclesRan > phase.MaxCyclesRan) phase.MaxCyclesRan = phase.CyclesRan;
                if (phase.CyclesRan < phase.MinCyclesRan || phase.MinCyclesRan == 0) phase.MinCyclesRan = phase.CyclesRan;
            }
            phase.Latency = ms;
            if (ms > phase.MaxLatency) phase.MaxLatency = ms;
            phase.TotalLatency += ms;
            if (phase.TotalLatency > phase.MaxTotalLatency) phase.MaxTotalLatency = phase.TotalLatency;
        }

        // Ends the phase that began at `start`; returns the next phase's start.
        internal static long Mark(ref Phase phase, long cyclesRan, long start)
        {
            long now = FastClock.Now();
            Update(ref phase, cyclesRan, now - start);
            return now;
        }

        private static string Row(string name, in Phase p, bool cycles) =>
            $"{name,5} {p.LastTotalLatency,6:0.0} / {p.MaxLatency,6:0.0} / {p.MaxTotalLatency,6:0.0}" +
            (cycles ? $" | {p.CyclesRan,5} / {p.MinCyclesRan,5} < {p.MaxCyclesRan,5}" : "");

        private static void EndWindow(ref Phase p)
        {
            p.LastTotalLatency = p.TotalLatency;
            p.TotalLatency = 0;
        }

        // Millions per second over the second that just ended; the counts start again.
        internal static double EeSpeed, IopSpeed, Vu0Speed, Vu1Speed;
        internal static void MeasureSpeeds(double seconds)
        {
            double scale = 1 / (seconds * 1_000_000.0);
            EeSpeed = EeCycles * scale;
            IopSpeed = IopCycles * scale;
            Vu0Speed = Vu0Cycles * scale;
            Vu1Speed = Vu1Cycles * scale;
            EeCycles = IopCycles = Vu0Cycles = Vu1Cycles = 0;
        }

        /// <summary>The window's text for the last <paramref name="seconds"/>; starts the next window.</summary>
        internal static string Build(double seconds, double vbs, double fps, ulong frame)
        {
            double eeRate = EeSpeed, iopRate = IopSpeed, vu0Rate = Vu0Speed, vu1Rate = Vu1Speed;
            eeMax = Math.Max(eeMax, eeRate);
            iopMax = Math.Max(iopMax, iopRate);
            vu0Max = Math.Max(vu0Max, vu0Rate);
            vu1Max = Math.Max(vu1Max, vu1Rate);

            string eeStatus = ee != null && ee.runState->PollingMode ? "PRK" : "RUN";
            string iopStatus = iop == null ? "RUN"
                : iop.runState->isParked ? "PRK"
                : iop.runState->PollingMode ? "POL" : "RUN";
            string vu0Status = vu0 != null && vu0.Running ? "RUN" : "PRK";
            string vu1Status = vu1 != null && vu1.Running ? "RUN" : "PRK";
            ulong eeRecomp = ee != null ? (ulong)Math.Max(0, ee.runState->recacheCounter) : 0UL;
            ulong iopRecomp = iop != null ? (ulong)Math.Max(0, iop.runState->recacheCounter) : 0UL;

            string text = string.Join('\n',
                $"FPS Limiter: {(HLE_Ram.Registers->LimitFPS ? "ON" : "OFF")}",
                $"VBS {vbs,6:0.0}",
                $"FPS {fps,6:0.0}{MetricsOverlay.WindowLines}",
                $"FRAME  {frame}",
                "",
                $"RECOMP EE {Math.Min(eeRecomp, 99999UL)} / {JITx86.MemoryBaseReuseCompileCount} |  IOP {Math.Min(iopRecomp, 99999UL)}",
                $" EE {eeStatus,-7} {eeRate,7:0.00} / {eeMax,7:0.00} MIPS",
                $"IOP {iopStatus,-7} {iopRate,7:0.00} / {iopMax,7:0.00} MIPS",
                $"VU0 {vu0Status,-7} {vu0Rate,7:0.00} / {vu0Max,7:0.00} mVPPS",
                $"VU1 {vu1Status,-7} {vu1Rate,7:0.00} / {vu1Max,7:0.00} mVPPS",
                "",
                $"VIF/GIF {Dmac.VifGifAllAtOnceTitleText} OD1 {Dmac.VifGifOd1TitleText}   OD2 {Dmac.VifGifOd2TitleText}",
                "",
                "      Latency  MaxTick  MaxTotal        Cycles",
                Row("ee", in Ee, true),
                Row("vu0", in Vu0, true),
                Row("vu1", in Vu1, true),
                Row("iop", in Iop, true),
                Row("spu2", in Spu2, false),
                Row("vif", in Vif, false),
                Row("hw", in Hw, false),
                Row("gs", in Gs, false));
            EndWindow(ref Ee); EndWindow(ref Vu0); EndWindow(ref Vu1); EndWindow(ref Iop);
            EndWindow(ref Spu2); EndWindow(ref Vif); EndWindow(ref Hw); EndWindow(ref Gs);
            return text;
        }
    }
}
