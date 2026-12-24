using System.Diagnostics;
using System.Text;
using PX86.PS1Emulator.GPU;
using Processor = PX86.PS1Emulator.CPU.CPU;

namespace PX86.PS1Emulator
{
    internal static unsafe class SystemMetrics
    {
        internal struct Phase
        {
            public double TotalLatency, MaxLatency, MaxTotalLatency;
            public long CyclesRan, MinCyclesRan, MaxCyclesRan;
        }

        internal static volatile bool Enabled;
        internal static Phase Cpu, Gpu, Timers, Cdrom, Sio, Spu, Dma, Render;
        private static double cpuMax;
        private static long lastGte, lastPolls, lastDecoded, lastGp0, lastGp1, lastPackets;
        private static long lastMerged, lastDispatches, lastTransfers, lastReads;
        private static long lastQueueWaits, lastQueueTicks, lastWorkerTicks, lastFenceTicks, lastFenceWaits;
        private static long lastSubmissions, lastBarriers;
        private static uint lastAudioFrames;
        private static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;

        internal static void Reset(Processor cpu, HWController.HWController hw, PS1Vulkan renderer)
        {
            Cpu = Gpu = Timers = Cdrom = Sio = Spu = Dma = Render = default;
            cpuMax = 0;
            lastGte = cpu.gte.CommandCount;
            lastPolls = cpu.PollingCounter;
            lastDecoded = cpu.runState->recacheCounter;
            lastGp0 = hw.gpu.GP0Words;
            lastGp1 = hw.gpu.GP1Words;
            lastPackets = hw.gpu.GP0Packets;
            lastMerged = renderer.MergedDraws;
            lastDispatches = renderer.Dispatches;
            lastTransfers = renderer.Transfers;
            lastReads = renderer.Readbacks;
            lastQueueWaits = renderer.QueueWaits;
            lastQueueTicks = renderer.QueueWaitTicks;
            lastWorkerTicks = renderer.WorkerTicks;
            lastFenceTicks = renderer.FenceWaitTicks;
            lastFenceWaits = renderer.FenceWaits;
            lastSubmissions = renderer.Submissions;
            lastBarriers = renderer.Barriers;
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
            string text = $"{name,6} {phase.TotalLatency,7:0.0} / {phase.MaxLatency,6:0.0} / {phase.MaxTotalLatency,7:0.0}";
            if (cycles)
                text += $" | {phase.CyclesRan,5} / {phase.MinCyclesRan,5} < {phase.MaxCyclesRan,5}";
            phase.TotalLatency = 0;
            return text;
        }

        internal static string Build(double seconds, double vbs, double fps, ulong frames, ulong draws, long cycles,
            bool limited, Processor cpu, HWController.HWController hw, PS1Vulkan renderer)
        {
            double mips = cycles / seconds / 1_000_000.0;
            cpuMax = Math.Max(cpuMax, mips);
            long gp0 = hw.gpu.GP0Words, gp1 = hw.gpu.GP1Words, packets = hw.gpu.GP0Packets;
            long merged = renderer.MergedDraws, dispatch = renderer.Dispatches;
            long transfers = renderer.Transfers, reads = renderer.Readbacks;
            long queueWaits = renderer.QueueWaits, queueTicks = renderer.QueueWaitTicks;
            long workerTicks = renderer.WorkerTicks, fenceTicks = renderer.FenceWaitTicks, fenceWaits = renderer.FenceWaits;
            long submissions = renderer.Submissions, barriers = renderer.Barriers;
            long gte = cpu.gte.CommandCount;
            long polls = cpu.PollingCounter, decoded = cpu.runState->recacheCounter;
            uint audioFrames = GameConsole.Audio.NativeState->PushedStereoFrames;
            int audioQueued = unchecked(GameConsole.Audio.NativeState->WriteFrame - GameConsole.Audio.NativeState->ReadFrame);

            StringBuilder text = new();
            text.AppendLine($"FPS Limiter: {(limited ? "ON" : "OFF")}");
            text.AppendLine($"VBS {vbs,6:0.0}");
            text.AppendLine($"FPS {fps,6:0.0}{MetricsOverlay.WindowLines}");
            text.AppendLine($"FRAME  {frames}");
            text.AppendLine();
            text.AppendLine($"R3000A {(cpu.runState->PollingMode ? "POL" : "RUN")} {mips,7:0.00} / {cpuMax,7:0.00} MIPS");
            text.AppendLine($"   GTE commands {(gte - lastGte) / seconds,9:0.0} /s");
            text.AppendLine();
            text.AppendLine($"SPU PCM {unchecked(audioFrames - lastAudioFrames),7:N0} ({unchecked(audioFrames - lastAudioFrames) / seconds,7:0} /s)");
            text.AppendLine($"Host audio queue {audioQueued,5:N0} frames  dropped {GameConsole.Audio.NativeState->DroppedStereoFrames,7:N0}  " +
                $"trimmed {Interlocked.Read(ref GameConsole.Audio.DroppedPCMFrames),7:N0}  underruns {Interlocked.Read(ref GameConsole.Audio.UnderrunEvents),5:N0} " +
                $"volume {GameConsole.Audio.Volume}  mute {GameConsole.Audio.Muted}");
            text.AppendLine();
            text.AppendLine($"GPU draws {draws / seconds,8:0.0} /s (GPU commands merged {merged - lastMerged,7:N0})");
            text.AppendLine();
            text.AppendLine("       Latency  MaxTick  MaxTotal        Cycles");
            text.AppendLine(Row("cpu", ref Cpu, true));
            text.AppendLine(Row("gpu", ref Gpu));
            text.AppendLine(Row("timers", ref Timers));
            text.AppendLine(Row("cdrom", ref Cdrom));
            text.AppendLine(Row("sio", ref Sio));
            text.AppendLine(Row("spu", ref Spu));
            text.AppendLine(Row("dma", ref Dma));
            text.AppendLine(Row("render", ref Render));
            text.AppendLine();
            text.AppendLine($"GPU commands {packets - lastPackets,9:N0} / window  GP0 words {gp0 - lastGp0,9:N0}  GP1 {gp1 - lastGp1,7:N0}");
            text.AppendLine($"Vulkan dispatches {dispatch - lastDispatches,7:N0}  barriers {barriers - lastBarriers,7:N0}  submissions {submissions - lastSubmissions,5:N0}");
            text.AppendLine($"Vulkan transfers {transfers - lastTransfers,8:N0}  readbacks {reads - lastReads,7:N0}");
            text.AppendLine($"GPU queue waits   {queueWaits - lastQueueWaits,7:N0} / {(queueTicks - lastQueueTicks) * MsPerTick,7:0.0} ms");
            text.AppendLine($"Vulkan fence waits {fenceWaits - lastFenceWaits,6:N0} / {(fenceTicks - lastFenceTicks) * MsPerTick,7:0.0} ms");
            text.AppendLine($"GPU worker {(workerTicks - lastWorkerTicks) * MsPerTick,9:0.0} ms  queued {renderer.QueuedBatches - renderer.CompletedBatches,5:N0}");
            text.AppendLine();
            text.AppendLine($"R3000A polling {polls - lastPolls,9:N0}  decode misses {decoded - lastDecoded,9:N0}");

            lastGte = gte;
            lastPolls = polls;
            lastDecoded = decoded;
            lastGp0 = gp0;
            lastGp1 = gp1;
            lastPackets = packets;
            lastMerged = merged;
            lastDispatches = dispatch;
            lastTransfers = transfers;
            lastReads = reads;
            lastQueueWaits = queueWaits;
            lastQueueTicks = queueTicks;
            lastWorkerTicks = workerTicks;
            lastFenceTicks = fenceTicks;
            lastFenceWaits = fenceWaits;
            lastSubmissions = submissions;
            lastBarriers = barriers;
            lastAudioFrames = audioFrames;
            return text.ToString();
        }
    }
}
