using System;

namespace PX86.N64Emulator
{
    // The system metrics window (side panel "Metrics"), as the PS2's: frame rates, the
    // VR4300/RSP rates and status, recompiles, and the emulation loop's per-iteration phase
    // latencies. The loop times its phases only while the window is shown, so a hidden
    // window costs one branch per iteration. Written by the emulation thread only.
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

        // Set from the side panel; read by the loop at each iteration.
        internal static volatile bool Enabled;

        internal static Phase Cpu, Rsp, Rdp, Vi, Ai, Gpu;
        internal static Phase RdpDecode, RdpSegments, RdpBins, RdpRecording, RdpSubmit, RdpFence, RdpSlot;
        internal static Phase RdpGpuExecution, RdpGpuUpload, RdpGpuDraw, RdpGpuWriteback;
        internal static Phase RdpGpuLoadSample, RdpGpuEnhancedSample, RdpGpuNativeSample, RdpGpuFillSample;
        internal static long RdpGpuSampledDispatches, RdpGpuSampledBatches;
        internal static bool RdpGpuTimestampAvailable;
        // Instructions run since the last window, and the best second seen.
        internal static long CpuCycles, RspCycles;
        private static long rdpCommandsSeen;
        internal static long RdpRectangleTiles, RdpDispatchedTiles, RdpRectangleCommands, RdpDispatchedCommands;
        internal static long RdpEnhancedTiles, RdpEnhancedOriginalTiles, RdpEnhancedScans, RdpEnhancedOriginalScans;
        internal static int RdpInternalScale = 1;
        // 0: CPU-visible host import, 1: imported device-local, 2: GPU-local RDP working copy.
        internal static int RdpMemoryPath;
        private static double cpuMax, rspMax, rdpMax;
        private static string lastGpuDispatchSample = "";

        internal static CPU? cpu;
        private static HWController.SP? sp;
        private static HWController.DPC? dpc;

        private static readonly double MsPerTick = 1000.0 / FastClock.Frequency;

        internal static void Link(CPU vr4300, HWController.SP signalProcessor, HWController.DPC displayProcessor)
        {
            cpu = vr4300;
            sp = signalProcessor;
            dpc = displayProcessor;
            rdpCommandsSeen = displayProcessor.Commands;
            lastGpuDispatchSample = "";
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

        private static string RdpDetailRow(string name, in Phase p) =>
            $"  {name,-10} {p.LastTotalLatency,6:0.0} / {p.MaxLatency,6:0.0} / {p.MaxTotalLatency,6:0.0}";

        private static void EndWindow(ref Phase p)
        {
            p.LastTotalLatency = p.TotalLatency;
            p.TotalLatency = 0;
        }

        // Millions per second over the second that just ended; the counts start again.
        internal static double CpuSpeed, RspSpeed;
        internal static void MeasureSpeeds(double seconds)
        {
            CpuSpeed = CpuCycles / seconds / 1_000_000.0;
            RspSpeed = RspCycles / seconds / 1_000_000.0;
            CpuCycles = RspCycles = 0;
        }

        /// <summary>The window's text for the last <paramref name="seconds"/>; starts the next window.</summary>
        internal static string Build(double seconds, double vbs, double fps, ulong frame, bool limitFps,
            double presents, double fullSyncs)
        {
            long rdpCommands = dpc != null ? dpc.Commands - rdpCommandsSeen : 0;
            if (dpc != null) rdpCommandsSeen = dpc.Commands;
            double cpuRate = CpuSpeed;
            double rspRate = RspSpeed;
            double rdpRate = rdpCommands / seconds / 1_000_000.0;
            cpuMax = Math.Max(cpuMax, cpuRate);
            rspMax = Math.Max(rspMax, rspRate);
            rdpMax = Math.Max(rdpMax, rdpRate);

            // RUN while executing; PRK when parked (the RSP halted, the RDP with no commands).
            string rspStatus = sp != null && (sp.State->Status & 1u) != 0 ? "PRK" : "RUN";
            string rdpStatus = dpc != null && dpc.Current >= dpc.End ? "PRK" : "RUN";

            // Close every phase before formatting this window's rates and totals.
            EndWindow(ref Cpu); EndWindow(ref Rsp); EndWindow(ref Rdp);
            EndWindow(ref Vi); EndWindow(ref Ai); EndWindow(ref Gpu);
            EndWindow(ref RdpDecode); EndWindow(ref RdpSegments); EndWindow(ref RdpBins);
            EndWindow(ref RdpRecording); EndWindow(ref RdpSubmit);
            EndWindow(ref RdpFence); EndWindow(ref RdpSlot); EndWindow(ref RdpGpuExecution);
            EndWindow(ref RdpGpuUpload); EndWindow(ref RdpGpuDraw); EndWindow(ref RdpGpuWriteback);
            EndWindow(ref RdpGpuLoadSample); EndWindow(ref RdpGpuEnhancedSample);
            EndWindow(ref RdpGpuNativeSample); EndWindow(ref RdpGpuFillSample);

            // Dispatch profiling is intentionally sparse (one in 32 batches).
            // Preserve the most recently completed sample when a one-second
            // metrics window has no new sample instead of hiding these rows.
            if (RdpGpuSampledBatches != 0)
            {
                lastGpuDispatchSample = string.Join('\n',
                    $"GPU dispatch sample ({RdpGpuSampledBatches} batches / {RdpGpuSampledDispatches} dispatches)",
                    RdpDetailRow("  load", in RdpGpuLoadSample),
                    RdpDetailRow("  enhanced", in RdpGpuEnhancedSample),
                    RdpDetailRow("  native", in RdpGpuNativeSample),
                    RdpDetailRow("  fill", in RdpGpuFillSample));
            }

            string text = string.Join('\n',
                $"FPS Limiter: {(limitFps ? "ON" : "OFF")}",
                $"VBS {vbs,6:0.0}",
                $"FPS {fps,6:0.0}  (guest scanout changes){MetricsOverlay.WindowLines}",
                $"FRAME  {frame}",
                $"Vulkan presents {presents:0.0}/s | RDP full syncs {fullSyncs:0.0}/s",
                "",
                $"RECOMP CPU {Math.Min(JITx86_VR4300.CompiledBlocks, 99999L)} |  RSP {Math.Min(JITx86_RSP.CompiledBlocks, 99999L)}",
                $"CPU {"RUN",-7} {cpuRate,7:0.00} / {cpuMax,7:0.00} MIPS",
                $"RSP {rspStatus,-7} {rspRate,7:0.00} / {rspMax,7:0.00} MIPS",
                $"RDP {rdpStatus,-7} {rdpRate,7:0.00} / {rdpMax,7:0.00} Mcmd/s",
                "",
                "    Window ms  MaxTick  MaxTotal        Cycles",
                Row("cpu", in Cpu, true),
                Row("rsp", in Rsp, true),
                Row("rdp", in Rdp, false),
                Row("vi", in Vi, false),
                Row("ai", in Ai, false),
                Row("gpu", in Gpu, false),
                "",
                "RDP detail",
                "           Window ms  MaxTick  MaxTotal",
                RdpDetailRow("decode", in RdpDecode),
                RdpDetailRow("segment", in RdpSegments),
                RdpDetailRow("bins", in RdpBins),
                RdpDetailRow("record", in RdpRecording),
                RdpDetailRow("submit", in RdpSubmit),
                RdpDetailRow("fence", in RdpFence),
                RdpDetailRow("slot", in RdpSlot),
                RdpGpuTimestampAvailable ? RdpDetailRow("GPU exec", in RdpGpuExecution) : "  GPU exec unavailable (no queue timestamps)",
                RdpGpuTimestampAvailable ? RdpDetailRow(" upload", in RdpGpuUpload) : "",
                RdpGpuTimestampAvailable ? RdpDetailRow(" draw/load", in RdpGpuDraw) : "",
                RdpGpuTimestampAvailable ? RdpDetailRow(" write", in RdpGpuWriteback) : "",
                RdpGpuSampledBatches == 0 && lastGpuDispatchSample.Length != 0 ?
                    "GPU dispatch (previous sample; none completed this window)\n" +
                    lastGpuDispatchSample : lastGpuDispatchSample,
                "",
                $"RDRAM {(RdpMemoryPath == 2 ? "GPU-local RDP copy" : RdpMemoryPath == 1 ? "Direct device-local import" : "Host-visible import")}",
                "",
                "RDP tile work (dispatched / unculled)",
                $"  tiles {RdpDispatchedTiles,10:N0} / {RdpRectangleTiles,10:N0}",
                $"  scans {RdpDispatchedCommands,10:N0} / {RdpRectangleCommands,10:N0}",
                $"RDP enhanced {RdpInternalScale}x (active / native-bin replay)",
                $"  tiles {RdpEnhancedTiles,10:N0} / {RdpEnhancedOriginalTiles,10:N0}",
                $"  scans {RdpEnhancedScans,10:N0} / {RdpEnhancedOriginalScans,10:N0}");
            RdpRectangleTiles = RdpDispatchedTiles = RdpRectangleCommands = RdpDispatchedCommands = 0;
            RdpEnhancedTiles = RdpEnhancedOriginalTiles = RdpEnhancedScans = RdpEnhancedOriginalScans = 0;
            RdpGpuSampledDispatches = RdpGpuSampledBatches = 0;
            return text;
        }
    }
}
