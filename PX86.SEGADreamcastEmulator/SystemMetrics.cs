using System.Diagnostics;
using System.Text;
using PX86.SEGADreamcastEmulator.PVR;

namespace PX86.SEGADreamcastEmulator
{
    // Per-second performance metrics: rates, processor throughput, audio queue
    // health, GPU work and the host time each subsystem took.
    internal static unsafe class SystemMetrics
    {
        internal struct Phase
        {
            public double TotalLatency, MaxLatency, MaxTotalLatency;
            public long CyclesRan, MinCyclesRan, MaxCyclesRan;
        }

        internal static volatile bool Enabled;
        internal static Phase Sh4, Arm7, Aica, Hw, Raster;
        private static double sh4Max, armMax;
        private static long lastSh4Ops, lastArmOps, lastDecodes, lastArmDecodes;
        private static long lastFrames, lastDraws, lastTriangles, lastUploads, lastSubmissions, lastWritebacks, lastWorker, lastPresented;
        private static long lastSamples, lastPackets, lastSectors, lastDmaBytes, lastMaple, lastRenders, lastFlips, lastVblanks;
        private static uint lastAudioFrames;
        private static int voicePeak;
        private static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;

        internal static void Reset(HWController.HWController hw, DreamcastVulkan renderer)
        {
            Sh4 = Arm7 = Aica = Hw = Raster = default;
            sh4Max = armMax = 0;
            voicePeak = 0;
            lastSh4Ops = hw.sh4.runState->Count;
            lastArmOps = hw.arm7.runState->Count;
            lastDecodes = hw.sh4.DecodeCount;
            lastArmDecodes = hw.arm7.DecodeCount;
            lastFrames = renderer.RasterFrames;
            lastDraws = renderer.RasterDraws;
            lastTriangles = renderer.RasterTriangles;
            lastUploads = renderer.UploadedWords;
            lastSubmissions = renderer.Submissions;
            lastWritebacks = renderer.Writebacks;
            lastWorker = renderer.WorkerTicks;
            lastPresented = (long)renderer.PresentedFrames;
            lastSamples = hw.aica.SamplesOut;
            lastPackets = hw.gdrom.PacketCount;
            lastSectors = hw.gdrom.SectorsRead;
            lastDmaBytes = hw.gdrom.DmaBytesTotal;
            lastMaple = hw.maple.DmaCount;
            lastRenders = (long)hw.pvr.RenderCount;
            lastFlips = (long)hw.pvr.Flips;
            lastVblanks = (long)hw.pvr.Frames;
            lastAudioFrames = GameConsole.Audio.NativeState->PushedStereoFrames;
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
            string text = $"{name,7} {phase.TotalLatency,7:0.0} / {phase.MaxLatency,6:0.0} / {phase.MaxTotalLatency,7:0.0}";
            if (cycles)
                text += $" | {phase.CyclesRan,5} / {phase.MinCyclesRan,5} < {phase.MaxCyclesRan,5}";
            phase.TotalLatency = 0;
            return text;
        }

        internal static string Build(double seconds, bool limited, HWController.HWController hw, DreamcastVulkan renderer)
        {
            long sh4Ops = hw.sh4.runState->Count, armOps = hw.arm7.runState->Count;
            long decodes = hw.sh4.DecodeCount, armDecodes = hw.arm7.DecodeCount;
            double sh4Mips = (sh4Ops - lastSh4Ops) / seconds / 1_000_000.0;
            double armMips = (armOps - lastArmOps) / seconds / 1_000_000.0;
            sh4Max = Math.Max(sh4Max, sh4Mips);
            armMax = Math.Max(armMax, armMips);
            long frames = renderer.RasterFrames, draws = renderer.RasterDraws, triangles = renderer.RasterTriangles;
            long uploads = renderer.UploadedWords, submissions = renderer.Submissions, writebacks = renderer.Writebacks;
            long worker = renderer.WorkerTicks, presented = (long)renderer.PresentedFrames;
            long samples = hw.aica.SamplesOut, packets = hw.gdrom.PacketCount, sectors = hw.gdrom.SectorsRead;
            long dmaBytes = hw.gdrom.DmaBytesTotal, maple = hw.maple.DmaCount;
            long renders = (long)hw.pvr.RenderCount, flips = (long)hw.pvr.Flips, vblanks = (long)hw.pvr.Frames;
            voicePeak = Math.Max(voicePeak, hw.aica.ActiveVoices);
            uint audioFrames = GameConsole.Audio.NativeState->PushedStereoFrames;
            int audioQueued = unchecked(GameConsole.Audio.NativeState->WriteFrame - GameConsole.Audio.NativeState->ReadFrame);

            StringBuilder text = new();
            text.AppendLine($"FPS Limiter: {(limited ? "ON" : "OFF")}");
            text.AppendLine($"FPS {(flips - lastFlips) / seconds,6:0.0}");
            text.AppendLine($"VBS {(vblanks - lastVblanks) / seconds,6:0.0}{MetricsOverlay.WindowLines}");
            text.AppendLine($"RENDERS {(renders - lastRenders) / seconds,6:0.0} /s");
            text.AppendLine($"FRAME  {vblanks}");
            text.AppendLine();
            text.AppendLine($"SH4  {(hw.sh4.runState->isParked ? "SLP" : "RUN")} {sh4Mips,7:0.00} / {sh4Max,7:0.00} MIPS");
            text.AppendLine($"ARM7 {(hw.aica.ArmReset ? "RST" : "RUN")} {armMips,7:0.00} / {armMax,7:0.00} MIPS");
            text.AppendLine();
            text.AppendLine($"AICA PCM {samples - lastSamples,7:N0} ({(samples - lastSamples) / seconds,7:0} /s)  voices {hw.aica.ActiveVoices,2} / {voicePeak,2}");
            text.AppendLine($"Host audio queue {audioQueued,5:N0} frames  pushed {unchecked(audioFrames - lastAudioFrames),7:N0}  dropped {GameConsole.Audio.NativeState->DroppedStereoFrames,7:N0}  " +
                $"trimmed {Interlocked.Read(ref GameConsole.Audio.DroppedPCMFrames),7:N0}  underruns {Interlocked.Read(ref GameConsole.Audio.UnderrunEvents),5:N0} " +
                $"volume {GameConsole.Audio.Volume}  mute {GameConsole.Audio.Muted}");
            text.AppendLine();
            text.AppendLine($"GPU frames {(frames - lastFrames) / seconds,6:0.0} /s  draws {(draws - lastDraws) / seconds,8:0} /s  triangles {(triangles - lastTriangles) / seconds,9:0} /s");
            text.AppendLine($"GPU writebacks {writebacks - lastWritebacks,5:N0}  uploads {uploads - lastUploads,9:N0} words  submissions {submissions - lastSubmissions,5:N0}");
            text.AppendLine($"GPU presented {(presented - lastPresented) / seconds,6:0.0} /s  worker {(worker - lastWorker) * MsPerTick,7:0.0} ms  queued {renderer.QueuedBatches,4:N0}");
            text.AppendLine();
            text.AppendLine($"GD-ROM packets {packets - lastPackets,6:N0}  sectors {sectors - lastSectors,6:N0}  DMA {(dmaBytes - lastDmaBytes) / 1024.0,8:0.0} KiB");
            text.AppendLine($"Maple DMA {maple - lastMaple,5:N0}");
            text.AppendLine();
            text.AppendLine("        Latency  MaxTick  MaxTotal        Cycles");
            text.AppendLine(Row("sh4", ref Sh4, true));
            text.AppendLine(Row("arm7", ref Arm7, true));
            text.AppendLine(Row("aica", ref Aica));
            text.AppendLine(Row("hw", ref Hw));
            text.AppendLine(Row("raster", ref Raster));
            text.AppendLine();
            text.AppendLine($"SH4 decode misses {decodes - lastDecodes,9:N0}  ARM7 decode misses {armDecodes - lastArmDecodes,9:N0}");

            lastSh4Ops = sh4Ops; lastArmOps = armOps; lastDecodes = decodes; lastArmDecodes = armDecodes;
            lastFrames = frames; lastDraws = draws; lastTriangles = triangles; lastUploads = uploads;
            lastSubmissions = submissions; lastWritebacks = writebacks; lastWorker = worker; lastPresented = presented;
            lastSamples = samples; lastPackets = packets; lastSectors = sectors; lastDmaBytes = dmaBytes; lastMaple = maple;
            lastRenders = renders; lastFlips = flips; lastVblanks = vblanks; lastAudioFrames = audioFrames;
            return text.ToString();
        }
    }
}
