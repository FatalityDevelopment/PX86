using PX86.XBOXEmulator.CPU;
using System.Diagnostics;
using System.Text;
using Processor = PX86.XBOXEmulator.CPU.CPU;

namespace PX86.XBOXEmulator
{
    internal static unsafe class SystemMetrics
    {
        internal struct Phase
        {
            public double TotalLatency, MaxLatency, MaxTotalLatency;
            public long CyclesRan, MinCyclesRan, MaxCyclesRan;
        }

        internal static volatile bool Enabled;
        internal static Phase Cpu, Gp, Ep, Lpc, Pit, Rtc, Smbus, Ide, Apu, Ac97, Hw, Render;
        internal static long BusServiceTicks;
        internal static ulong BusServiceRequests, BusServiceSamples;
        internal static ulong BusReads, BusWrites, PortReads, PortWrites, InterruptAcks;
        private static readonly Dictionary<(uint PC, uint Address), uint> sampledReads = new(256);
        internal static void SampleBusRead(uint pc, uint address)
        {
            var key = (pc, address);
            sampledReads.TryGetValue(key, out uint count);
            sampledReads[key] = count + 1;
        }
        private static readonly uint[] epEntrySamples = new uint[4096];
        private static int epSampleCountdown;
        internal static void SampleEpEntry(DSP.DSP ep)
        {
            if (--epSampleCountdown > 0) return;
            epSampleCountdown = 127;
            uint pc = ep.GlobalIndex;
            if (ep.Running && !ep.Waiting && pc < (uint)epEntrySamples.Length) epEntrySamples[pc]++;
        }
        private static double cpuMax, gpMax, epMax;
        private static ulong lastInstructions, lastGp, lastEp, lastDropped, lastGpPolling, lastEpPolling;
        private static uint lastCompleted, lastFailed;
        private static ulong lastBlockCompiles, lastTailCompiles, lastSplitReuses, lastStepReuses;
        private static ulong CountDelta(ulong current, ulong previous) => current >= previous ? current - previous : current;
        private static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;

        internal static void Reset(Processor cpu, HWController.HWController hw, ulong droppedFrames)
        {
            Cpu = Gp = Ep = Lpc = Pit = Rtc = Smbus = Ide = Apu = Ac97 = Hw = Render = default;
            cpuMax = gpMax = epMax = 0;
            sampledReads.Clear();
            Array.Clear(epEntrySamples); epSampleCountdown = 1;
            BusServiceTicks = 0; BusServiceRequests = BusServiceSamples = 0;
            BusReads = BusWrites = PortReads = PortWrites = InterruptAcks = 0;
            lastGp = hw.apu.gp.RetiredInstructions;
            lastEp = hw.apu.ep.RetiredInstructions;
            lastGpPolling = hw.apu.gp.runState.PollingCycles;
            lastEpPolling = hw.apu.ep.runState.PollingCycles;
            lastInstructions = cpu.RetiredInstructions;
            lastDropped = droppedFrames;
            lastCompleted = hw.smbus.CompletedTransfers;
            lastFailed = hw.smbus.FailedTransfers;
            lastBlockCompiles = JITx86_x86ia32.BlockCompiles;
            lastTailCompiles = JITx86_x86ia32.TransientCompiles;
            lastSplitReuses = JITx86_x86ia32.SplitReuses;
            lastStepReuses = JITx86_x86ia32.StepReuses;
        }

        // Phase timing samples one slice in TimedInterval: a timestamp per
        // device phase per 7 us slice cost ~9% of the console thread. Totals
        // are scaled by the interval; per-tick maxima come from timed slices.
        private const int TimedInterval = 16;
        private static uint sliceTick;
        internal static bool Timed;
        internal static bool BeginSlice() => Timed = Enabled && (++sliceTick & (TimedInterval - 1)) == 0;

        internal static long Mark(ref Phase phase, long cycles, long start)
        {
            long now = Stopwatch.GetTimestamp();
            double ms = (now - start) * MsPerTick;
            phase.TotalLatency += ms * TimedInterval;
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

        internal static string Build(double seconds, double vbs, double fps, ulong frames, bool limited,
            Processor cpu, HWController.HWController hw, ulong droppedFrames, string rendererMetrics, string rendererDetail, string rendererScale)
        {
            ulong instructions = cpu.RetiredInstructions;
            double mips = (instructions - lastInstructions) / seconds / 1_000_000.0;
            cpuMax = Math.Max(cpuMax, mips);
            ulong gpInstructions = hw.apu.gp.RetiredInstructions, epInstructions = hw.apu.ep.RetiredInstructions;
            double gpMips = (gpInstructions-lastGp)/seconds/1_000_000.0, epMips = (epInstructions-lastEp)/seconds/1_000_000.0;
            gpMax=Math.Max(gpMax,gpMips); epMax=Math.Max(epMax,epMips);
            lastGp=gpInstructions;lastEp=epInstructions;
            ulong dropped = droppedFrames;
            uint completed = hw.smbus.CompletedTransfers, failed = hw.smbus.FailedTransfers;

            StringBuilder text = new();
            text.AppendLine($"FPS Limiter: {(limited ? "ON" : "OFF")}");
            text.AppendLine($"VBS {vbs,6:0.0}");
            text.AppendLine($"FPS {fps,6:0.0}{MetricsOverlay.WindowLines}");
            text.AppendLine($"FRAME  {frames}");
            text.AppendLine();
            text.AppendLine($"X86IA32 {(cpu.IsHalted ? "HLT" : "RUN"),-7} {mips,7:0.00} / {cpuMax,7:0.00} MIPS");
            text.AppendLine($"     GP {((hw.apu.gp.NativeMode ? "JIT" : "INT") + (hw.apu.gp.Running && !hw.apu.gp.Waiting ? " RUN" : " HLT")),-7} {gpMips,7:0.00} / {gpMax,7:0.00} MIPS");
            text.AppendLine($"     EP {((hw.apu.ep.NativeMode ? "JIT" : "INT") + (hw.apu.ep.Running && !hw.apu.ep.Waiting ? " RUN" : " HLT")),-7} {epMips,7:0.00} / {epMax,7:0.00} MIPS");
            text.AppendLine();
            ulong blocks = JITx86_x86ia32.BlockCompiles, tails = JITx86_x86ia32.TransientCompiles;
            ulong splitHits = JITx86_x86ia32.SplitReuses, stepHits = JITx86_x86ia32.StepReuses;
            text.AppendLine($"RECOMP {blocks} / {tails}  resets {JITx86_x86ia32.CacheResets}");
            text.AppendLine($"Efficiency (x64:IA32): {(JITx86_x86ia32.GuestBytes == 0 ? 0 : (double)JITx86_x86ia32.NativeBytes / JITx86_x86ia32.GuestBytes):F2}:1");
            text.AppendLine();
            text.AppendLine("       Latency  MaxTick  MaxTotal        Cycles");
            text.AppendLine(Row("cpu", ref Cpu, true));
            text.AppendLine(Row("gp", ref Gp, true));
            text.AppendLine(Row("ep", ref Ep, true));
            text.AppendLine(Row("lpc", ref Lpc));
            text.AppendLine(Row("pit", ref Pit));
            text.AppendLine(Row("rtc", ref Rtc));
            text.AppendLine(Row("smbus", ref Smbus));
            text.AppendLine(Row("ide", ref Ide));
            text.AppendLine(Row("apu", ref Apu));
            text.AppendLine(Row("ac97", ref Ac97));
            text.AppendLine(Row("hw", ref Hw));
            text.AppendLine(Row("render", ref Render));
            text.AppendLine();
            text.AppendLine($"NV2A dropped frames {dropped - lastDropped,7:N0} / window");
            text.AppendLine($"SMBus transfers {completed - lastCompleted,7:N0}  failed {failed - lastFailed,7:N0}");
            text.AppendLine($"USB0 TD {hw.usb0.CompletedTransfers:N0} failed {hw.usb0.FailedTransfers:N0}  pad addr {hw.usb0.ControllerAddress} cfg {hw.usb0.ControllerConfigured} reports {hw.usb0.ControllerReports:N0}");

            string vpClipping = hw.apu.ReadClippingMetrics(), pcmClipping = hw.ac97.ReadClippingMetrics();
            text.AppendLine(hw.apu.ReadAudioMetrics());
            text.AppendLine(hw.ac97.ReadAudioMetrics());
            var audio = GameConsole.Audio;
            var state = audio.NativeState;
            int queue = unchecked(Volatile.Read(ref state->WriteFrame) - Volatile.Read(ref state->ReadFrame));
            text.AppendLine($"Host PCM pushed {state->PushedStereoFrames} consumed {state->ConsumedStereoFrames} queue {queue}");
            text.AppendLine($"  dropped {state->DroppedStereoFrames} underruns {Interlocked.Read(ref audio.UnderrunEvents)} volume {audio.Volume} mute {audio.Muted} result {audio.Result}");

            text.Append(rendererMetrics);
            text.AppendLine();
            text.AppendLine($"  emit/s {CountDelta(blocks, lastBlockCompiles)/seconds:0} / {CountDelta(tails, lastTailCompiles)/seconds:0}  arena {JITx86_x86ia32.CacheBytes/1048576.0:0.0} MiB");
            text.AppendLine($"  repeat heads {JITx86_x86ia32.RepeatedHeadCompiles} single {JITx86_x86ia32.SingleInstructionCompiles} avg ops {(blocks == 0 ? 0 : (double)JITx86_x86ia32.EmittedInstructions / blocks):0.0} reuse {JITx86_x86ia32.CFGReuses}");
            text.AppendLine($"  sections {JITx86_x86ia32.EmittedSections} single {JITx86_x86ia32.SingleInstructionSections} avg {(JITx86_x86ia32.EmittedSections == 0 ? 0 : (double)JITx86_x86ia32.EmittedInstructions / JITx86_x86ia32.EmittedSections):0.0} max {JITx86_x86ia32.LargestSection}");
            text.AppendLine($"  split {JITx86_x86ia32.SplitCompiles} reuse/s {CountDelta(splitHits,lastSplitReuses)/seconds:0}  step {JITx86_x86ia32.StepCompiles} reuse/s {CountDelta(stepHits,lastStepReuses)/seconds:0}");
            text.AppendLine($"  recovery {JITx86_x86ia32.TailBytes/1024.0:0} KiB resets {JITx86_x86ia32.TailResets}");
            text.AppendLine($"  unpublish ctx {JITx86_x86ia32.ContextUnpublishes} map {JITx86_x86ia32.MappingUnpublishes} writes {cpu.runState->NativeCodeWrites}");
            text.AppendLine($"  mode {JITx86_x86ia32.ModeEvents} translate {JITx86_x86ia32.TranslationEvents} invlpg {JITx86_x86ia32.PageInvalidations} relink {JITx86_x86ia32.TranslationRelinks}");
            lastBlockCompiles = blocks; lastTailCompiles = tails;
            lastSplitReuses = splitHits; lastStepReuses = stepHits;
            text.AppendLine($"  CPU bus/s {BusReads/seconds:0}R {BusWrites/seconds:0}W  port {PortReads/seconds:0}R {PortWrites/seconds:0}W INTA {InterruptAcks/seconds:0}");
            text.AppendLine($"  bus service est {(BusServiceSamples == 0 ? 0 : BusServiceTicks * MsPerTick * BusServiceRequests / BusServiceSamples):0.0} ms (included in cpu; {BusServiceSamples} samples)");
            text.AppendLine(hw.ide.ReadDiscMetrics());
            text.AppendLine(hw.rtc.ReadDebugState());
            foreach (var sample in sampledReads.OrderByDescending(x => x.Value).Take(5))
                text.AppendLine($"  MMIO read PC={sample.Key.PC:X8} PA={sample.Key.Address:X8} samples={sample.Value}");
            ulong gpPolling = hw.apu.gp.runState.PollingCycles, epPolling = hw.apu.ep.runState.PollingCycles;
            text.AppendLine($"  DSP polling idle clocks/s GP {CountDelta(gpPolling,lastGpPolling)/seconds:0} EP {CountDelta(epPolling,lastEpPolling)/seconds:0}  PC {hw.apu.gp.GlobalIndex:X6}/{hw.apu.ep.GlobalIndex:X6} status {hw.apu.gp.runState.FrameStatus:X2}/{hw.apu.ep.runState.FrameStatus:X2}");
            lastGpPolling = gpPolling; lastEpPolling = epPolling;
            text.AppendLine(rendererDetail);
            foreach (int pc in Enumerable.Range(0, epEntrySamples.Length).Where(i => epEntrySamples[i] != 0)
                .OrderByDescending(i => epEntrySamples[i]).Take(5))
                text.AppendLine($"  EP slice entry PC={pc:X6} opcode={hw.apu.ep.ProfileOpcode((uint)pc):X6} samples={epEntrySamples[pc]}");
            text.AppendLine(vpClipping);
            text.AppendLine(pcmClipping);
            text.AppendLine(rendererScale);
            Array.Clear(epEntrySamples);
            sampledReads.Clear();
            BusServiceTicks = 0; BusServiceRequests = BusServiceSamples = 0;
            BusReads = BusWrites = PortReads = PortWrites = InterruptAcks = 0;

            lastInstructions = instructions;
            lastDropped = dropped;
            lastCompleted = completed;
            lastFailed = failed;
            return text.ToString();
        }
    }
}
