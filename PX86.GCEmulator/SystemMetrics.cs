using System.Diagnostics;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator
{
    // Same report layout and per-window latency accounting as PS2 and N64.
    // The emulation thread writes metrics only while the metrics window is visible.
    internal static unsafe class SystemMetrics
    {
        internal struct Phase
        {
            public double Latency;
            public double MaxLatency;
            public double TotalLatency;
            public double LastTotalLatency;
            public double MaxTotalLatency;
            public long CyclesRan;
            public long MinCyclesRan;
            public long MaxCyclesRan;
        }

        internal static volatile bool Enabled;
        internal static Phase Cpu, Dsp, Io, Gx, Vi, AiSi, Present, EfbReadback, XfbCopy;
        internal static ulong GekkoCycles, DspCycles;
        // Completed native block builds in this reporting window. Decode
        // misses and entry-label reuse are not native recompilations.
        internal static ulong GekkoRecompiles, DspRecompiles;
        internal static long GekkoCompileTicks, DspCompileTicks;
        internal static ulong DspAudioFrames, DspAudioNonzeroFrames;
        // Hardware operations initiated by guest instructions. These counters expose
        // the work hidden inside the inclusive Gekko RunX timing boundary.
        internal static ulong GekkoMmioReads, GekkoMmioWrites, GekkoFifoBytes;
        internal static ulong GekkoEfbReads, GekkoEfbWrites, GekkoHardwarePending;
        internal static ulong GekkoPaired, GekkoFloating, GekkoLoads, GekkoStores, GekkoDecoded;
        internal static ulong GekkoSlowSlices;
        internal static double GekkoSlowSliceMs;
        internal static Phase Cp;
        internal static ulong GxStateReuses, GxStateRebuilds, GxRamSourceReuses, GxMergedNativeDraws;
        internal static ulong GxTextureBindings, GxNewTextures, GxUploadedVertexPages;
        internal static ulong GxImagesRecycled, GxScratchReused, GxScratchCreated;
        internal static ulong SiAutoPolls, SiHighReads, SiLowReads, SiDirectReads, SiStatusReads;
        internal static ulong SiPollWrites, SiIntervalCycles, SiPeakPollCycles;
        internal static long CpDrawTicks, GxPipelineLookupTicks, GxTextureBindTicks, GxVertexUploadTicks;
        internal static ulong CpDrawCalls, CpUnchangedConfigWrites;
        internal static uint SiLastHigh;
        internal static long SiHostKeyDowns, SiHostKeyUps;
        internal static long GpuFenceTicks;
        internal static ulong GpuFenceWaits;
        internal static ulong GxCopyReuse, GxCopyDispatches;
        internal static ulong GxPipelineCreates;
        internal static double GxPipelineMs, GxPipelineMaxMs;
        private static double cpuMax, dspMax;
        private static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;

        internal static void Reset()
        {
            Cpu = Dsp = Io = Gx = Cp = Vi = AiSi = Present = EfbReadback = XfbCopy = default;
            GxStateReuses = GxStateRebuilds = GxRamSourceReuses = GxMergedNativeDraws = 0;
            GxTextureBindings = GxNewTextures = GxUploadedVertexPages = 0;
            GxImagesRecycled = GxScratchReused = GxScratchCreated = 0;
            SiAutoPolls = SiHighReads = SiLowReads = SiDirectReads = SiStatusReads = 0;
            SiPollWrites = SiIntervalCycles = SiPeakPollCycles = 0;
            CpDrawTicks = GxPipelineLookupTicks = GxTextureBindTicks = GxVertexUploadTicks = 0;
            CpDrawCalls = CpUnchangedConfigWrites = 0;
            SiLastHigh = 0;
            Interlocked.Exchange(ref SiHostKeyDowns, 0);
            Interlocked.Exchange(ref SiHostKeyUps, 0);
            GekkoCycles = DspCycles = DspAudioFrames = DspAudioNonzeroFrames = 0;
            GekkoRecompiles = DspRecompiles = 0;
            GekkoCompileTicks = DspCompileTicks = 0;
            GekkoMmioReads = GekkoMmioWrites = GekkoFifoBytes = 0;
            Array.Clear(RAM.GX_FIFO_NATIVE_COUNTS);
            GekkoEfbReads = GekkoEfbWrites = GekkoHardwarePending = 0;
            GekkoPaired = GekkoFloating = GekkoLoads = GekkoStores = GekkoDecoded = 0;
            GpuFenceTicks = 0;
            GpuFenceWaits = 0;
            GxCopyReuse = GxCopyDispatches = 0;
            GxPipelineCreates = 0;
            GxPipelineMs = GxPipelineMaxMs = 0;
            GekkoSlowSlices = 0;
            GekkoSlowSliceMs = 0;
            cpuMax = dspMax = 0;
        }

        internal static long Mark(ref Phase phase, long cycles, long start)
        {
            long now = Stopwatch.GetTimestamp();
            double ms = (now - start) * MsPerTick;
            phase.Latency = ms;
            if (ms > phase.MaxLatency) phase.MaxLatency = ms;
            phase.TotalLatency += ms;
            if (phase.TotalLatency > phase.MaxTotalLatency) phase.MaxTotalLatency = phase.TotalLatency;
            if (cycles > 0)
            {
                phase.CyclesRan = cycles;
                if (cycles < phase.MinCyclesRan || phase.MinCyclesRan == 0) phase.MinCyclesRan = cycles;
                if (cycles > phase.MaxCyclesRan) phase.MaxCyclesRan = cycles;
            }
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
        internal static double GekkoSpeed, DspSpeed;
        internal static void MeasureSpeeds(double seconds)
        {
            GekkoSpeed = GekkoCycles / seconds / 1_000_000.0;
            DspSpeed = DspCycles / seconds / 1_000_000.0;
            GekkoCycles = DspCycles = 0;
        }

        internal static string Build(double seconds, double vbs, double fps, ulong frame, double drawsPerSecond, bool limitFps)
        {
            double cpuRate = GekkoSpeed;
            double dspRate = DspSpeed;
            ulong gekkoRecompiles = GekkoRecompiles, dspRecompiles = DspRecompiles;
            long gekkoCompileTicks = GekkoCompileTicks, dspCompileTicks = DspCompileTicks;
            GekkoRecompiles = DspRecompiles = 0;
            GekkoCompileTicks = DspCompileTicks = 0;
            ulong dspAudioFrames = DspAudioFrames;
            ulong dspNonzero = DspAudioNonzeroFrames;
            int audioQueued = unchecked(GameConsole.Audio.NativeState->WriteFrame -
                GameConsole.Audio.NativeState->ReadFrame);
            uint audioDropped = GameConsole.Audio.NativeState->DroppedStereoFrames;
            long audioUnderruns = Interlocked.Read(ref GameConsole.Audio.UnderrunEvents);
            long audioTrimmed = Interlocked.Read(ref GameConsole.Audio.DroppedPCMFrames);
            cpuMax = Math.Max(cpuMax, cpuRate);
            dspMax = Math.Max(dspMax, dspRate);
            DspAudioFrames = DspAudioNonzeroFrames = 0;
            string dspStatus = (RAM.HW_REGS[HWController.DSPInterface.CONTROL] & 4) != 0 ? "PRK" : "RUN";
            ulong reuses = GxStateReuses, rebuilds = GxStateRebuilds, ramReuses = GxRamSourceReuses, mergedNative = GxMergedNativeDraws;
            ulong textureBinds = GxTextureBindings, newTextures = GxNewTextures, vertexPages = GxUploadedVertexPages;
            ulong imageReuses = GxImagesRecycled, scratchReuses = GxScratchReused, scratchCreates = GxScratchCreated;
            ulong siPolls = SiAutoPolls, siHigh = SiHighReads, siLow = SiLowReads;
            ulong siDirect = SiDirectReads, siStatus = SiStatusReads;
            ulong siWrites = SiPollWrites, siInterval = SiIntervalCycles, siPeak = SiPeakPollCycles;
            long cpDrawTicks = CpDrawTicks, pipelineTicks = GxPipelineLookupTicks;
            long textureTicks = GxTextureBindTicks, vertexTicks = GxVertexUploadTicks;
            ulong cpDrawCalls = CpDrawCalls;
            ulong unchangedConfig = CpUnchangedConfigWrites;
            uint siLast = SiLastHigh;
            long hostDown = Interlocked.Exchange(ref SiHostKeyDowns, 0);
            long hostUp = Interlocked.Exchange(ref SiHostKeyUps, 0);
            ulong fifoNativeStores = RAM.GX_FIFO_NATIVE_COUNTS[0];
            ulong mmioReads = GekkoMmioReads, mmioWrites = GekkoMmioWrites + fifoNativeStores;
            ulong fifoBytes = GekkoFifoBytes + RAM.GX_FIFO_NATIVE_COUNTS[1], efbReads = GekkoEfbReads, efbWrites = GekkoEfbWrites;
            ulong pending = GekkoHardwarePending, fenceWaits = GpuFenceWaits;
            ulong copyReuses = GxCopyReuse, copyDispatches = GxCopyDispatches;
            ulong dspGuardHits = HWController.HWController.Dsp.nativeState == null ? 0 :
                HWController.HWController.Dsp.nativeState->GuardedEntryCount;
            ulong dspNativeRelinks = HWController.HWController.Dsp.nativeState == null ? 0 :
                HWController.HWController.Dsp.nativeState->NativeSameHeadLinks;
            if (HWController.HWController.Dsp.nativeState != null)
            {
                HWController.HWController.Dsp.nativeState->GuardedEntryCount = 0;
                HWController.HWController.Dsp.nativeState->NativeSameHeadLinks = 0;
            }
            double fenceMs = GpuFenceTicks * MsPerTick;
            ulong pipelineCreates = GxPipelineCreates;
            double pipelineMs = GxPipelineMs, pipelineMaxMs = GxPipelineMaxMs;
            ulong paired = GekkoPaired, floating = GekkoFloating;
            ulong loads = GekkoLoads, stores = GekkoStores, decoded = GekkoDecoded;
            ulong slowSlices = GekkoSlowSlices;
            double slowSliceMs = GekkoSlowSliceMs;
            GxStateReuses = GxStateRebuilds = GxRamSourceReuses = GxMergedNativeDraws = 0;
            GxTextureBindings = GxNewTextures = GxUploadedVertexPages = 0;
            GxImagesRecycled = GxScratchReused = GxScratchCreated = 0;
            SiAutoPolls = SiHighReads = SiLowReads = SiDirectReads = SiStatusReads = 0;
            SiPollWrites = SiPeakPollCycles = 0;
            CpDrawTicks = GxPipelineLookupTicks = GxTextureBindTicks = GxVertexUploadTicks = 0;
            CpDrawCalls = CpUnchangedConfigWrites = 0;
            GekkoMmioReads = GekkoMmioWrites = GekkoFifoBytes = 0;
            Array.Clear(RAM.GX_FIFO_NATIVE_COUNTS);
            GekkoEfbReads = GekkoEfbWrites = GekkoHardwarePending = 0;
            GpuFenceTicks = 0;
            GpuFenceWaits = 0;
            GxCopyReuse = GxCopyDispatches = 0;
            GxPipelineCreates = 0;
            GxPipelineMs = GxPipelineMaxMs = 0;
            GekkoPaired = GekkoFloating = GekkoLoads = GekkoStores = GekkoDecoded = 0;
            GekkoSlowSlices = 0;
            GekkoSlowSliceMs = 0;

            EndWindow(ref Cpu); EndWindow(ref Dsp); EndWindow(ref Io);
            EndWindow(ref Gx); EndWindow(ref Cp); EndWindow(ref Vi); EndWindow(ref AiSi);
            EndWindow(ref Present); EndWindow(ref EfbReadback); EndWindow(ref XfbCopy);

            return string.Join('\n',
                $"FPS Limiter: {(limitFps ? "ON" : "OFF")}",
                $"VBS {vbs,6:0.0}",
                $"FPS {fps,6:0.0}{MetricsOverlay.WindowLines}",
                $"FRAME  {frame}",
                "",
                $"RECOMP GEKKO {gekkoRecompiles:N0} / {gekkoCompileTicks * MsPerTick:0.0} ms  |  " +
                    $"DSP {dspRecompiles:N0} / {dspCompileTicks * MsPerTick:0.0} ms (this window)",
                $"GEKKO RUN     {cpuRate,7:0.00} / {cpuMax,7:0.00} MIPS",
                $"  DSP {dspStatus,-7} {dspRate,7:0.00} / {dspMax,7:0.00} MIPS",
                $"DSP audio DMA {((RAM.HW_REGS[HWController.DSPInterface.AUDIO_CONTROL] & 0x8000) != 0 ? "ON " : "OFF")} " +
                    $"frames {dspAudioFrames,7:N0} ({dspAudioFrames / seconds,7:0} /s)  remaining {HWController.DSPInterface.AudioBlocks,5:N0} " +
                    $"addr 0x{HWController.DSPInterface.AudioAddress:X8}",
                $"DSP PCM nonzero {dspNonzero,7:N0} / {dspAudioFrames,7:N0} DMA frames",
                $"DSP guarded native heads {dspGuardHits,9:N0} / window; same-head direct relinks {dspNativeRelinks,9:N0}", 
                $"Host audio queue {audioQueued,5:N0} frames  dropped {audioDropped,7:N0}  " +
                    $"trimmed {audioTrimmed,7:N0}  underruns {audioUnderruns,5:N0} " +
                    $"volume {GameConsole.Audio.Volume}  mute {GameConsole.Audio.Muted}",
                $"GX draws {drawsPerSecond,8:0.0} /s (GPU commands merged {mergedNative,7:N0})",
                "",
                "      Latency  MaxTick  MaxTotal        Cycles",
                Row("gekko", in Cpu, true),
                Row("dsp", in Dsp, true),
                Row("io", in Io, false),
                Row("gx", in Gx, false),
                Row("cp", in Cp, false),
                // CP's total is inclusive of all BP-initiated XFB copies and
                // other Vulkan work. Do not label that time as FIFO decoding.
                $"CP draw calls {cpDrawCalls,9:N0} / {cpDrawTicks * MsPerTick,6:0.0} ms " +
                    $"(other CP incl XFB: {Math.Max(0, Cp.LastTotalLatency - cpDrawTicks * MsPerTick),6:0.0} ms)",
                $"CP residual after draw + XFB (includes other BP work): " +
                    $"{Math.Max(0, Cp.LastTotalLatency - cpDrawTicks * MsPerTick - XfbCopy.LastTotalLatency),6:0.0} ms; " +
                    $"unchanged CP config writes {unchangedConfig:N0}",
                $"GX draw prep: pipeline {pipelineTicks * MsPerTick,6:0.0} ms  textures {textureTicks * MsPerTick,6:0.0} ms  vertex {vertexTicks * MsPerTick,6:0.0} ms",
                Row("vi", in Vi, false),
                Row("ai/si", in AiSi, false),
                Row("gpu", in Present, false),
                Row("efb", in EfbReadback, false),
                Row("xfb", in XfbCopy, false),
                "",
                $"GEKKO sample ~1/127 PS {paired * 127,9:N0} FPU {floating * 127,9:N0}",
                $"GEKKO sample ~1/127 LD {loads * 127,9:N0} ST {stores * 127,9:N0}",
                $"GEKKO slow slices (>1 ms): {slowSlices,7:N0} / {slowSliceMs,7:0.0} ms",
                $"GEKKO decode misses {decoded,9:N0}",
                $"GEKKO MMIO  read {mmioReads,9:N0}  write {mmioWrites,9:N0}",
                $"FIFO submitted {fifoBytes,10:N0} bytes  native gather stores {fifoNativeStores,10:N0}", 
                $"EFB read {efbReads,9:N0}  write {efbWrites,9:N0}  pending {pending,7:N0}",
                $"Vulkan fence waits {fenceWaits,7:N0} / {fenceMs,7:0.0} ms",
                $"GX copies reused {copyReuses,7:N0} / computed {copyDispatches,7:N0}",
                $"GX pipeline creates {pipelineCreates,7:N0} / {pipelineMs,7:0.0} ms (max {pipelineMaxMs:0.0} ms)",
                $"GX state reused {reuses,9:N0} rebuilt {rebuilds,9:N0} RAM-only reuse {ramReuses,9:N0}",
                $"GX texture binds {textureBinds,8:N0} updates {newTextures,8:N0} vertex pages {vertexPages,8:N0}",
                $"GX recycled images {imageReuses,8:N0} reused decode buffers {scratchReuses,8:N0} new decode pairs {scratchCreates,8:N0}",
                $"SI host key down/up {hostDown,6:N0}/{hostUp,6:N0}  host 0x{unchecked((ulong)Volatile.Read(ref HWController.SI.Controllers[0].State)):X16}",
                $"SI poll {siPolls,7:N0}  H/L reads {siHigh,6:N0}/{siLow,6:N0}  direct/status {siDirect,6:N0}/{siStatus,6:N0}",
                $"SI POLL 0x{RAM.HW_REGS[HWController.SI.POLL]:X8}  STATUS 0x{RAM.HW_REGS[HWController.SI.STATUS]:X8}  last H 0x{siLast:X8}",
                $"SI poll writes {siWrites,6:N0}  count {HWController.SI.PollCount,4}  field {HWController.VI.Fields}  VI halfline {HWController.VI.HalfLine}",
                $"SI elapsed/interval {HWController.SI.PollCycles,12:N0} / {siInterval,12:N0} cycles (peak {siPeak,12:N0})  VI V 0x{RAM.HW_REGS[HWController.VI.VERTICAL]:X8}");
        }
    }
}
