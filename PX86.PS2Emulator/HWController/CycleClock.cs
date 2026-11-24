using PX86;
using System;
using System.Runtime.CompilerServices;

namespace PX86.PS2Emulator.HWController
{
    public enum CycleProcessor
    {
        EE = 0,
        IOP = 1,
        CDVD = 2,
        GS = 3,
        GSFrame = 4,
        GSField = 5,
        GSScanline = 6,
        VU0 = 7,
        VU1 = 8,
        VIF0 = 9,
        VIF1 = 10,
        GIF = 11,
        IPU = 12,
        SPU2 = 13,
        SPU2Sample = 14,
        SIF = 15,
        SIO = 16,
        SIO2 = 17,
        DEV9 = 18,
        USB = 19,
        EEDMAC = 20,
        IOPDMAC = 21,
        Count = 22
    }

    public enum CycleVideoMode
    {
        NTSC = 0,
        PAL = 1
    }

    public static class CycleClock
    {
        public const ulong EE_CLOCK = 294_912_000ul;
        public const ulong IOP_CLOCK = 36_864_000ul;
        public const ulong GS_CLOCK = 147_456_000ul;
        public const ulong CDVD_CLOCK = 32_768ul;
        public const ulong EE_DMAC_CLOCK = EE_CLOCK / 2ul;
        public const ulong IOP_DMAC_CLOCK = IOP_CLOCK;
        public const ulong VU0_CLOCK = EE_CLOCK;
        public const ulong VU1_CLOCK = EE_CLOCK;
        public const ulong VIF0_CLOCK = EE_CLOCK;
        public const ulong VIF1_CLOCK = EE_CLOCK;
        public const ulong GIF_CLOCK = EE_CLOCK;
        public const ulong IPU_CLOCK = EE_CLOCK;
        public const ulong SPU2_CLOCK = IOP_CLOCK;
        public const ulong GS_FRAME_CLOCK = 30ul;
        public const ulong GS_FIELD_CLOCK = 60ul;
        public const ulong PAL_FIELD_CLOCK = 50ul;
        public const ulong SPU2_SAMPLE_CLOCK = 48_000ul;
        public const ulong SIF_CLOCK = IOP_CLOCK;
        public const ulong SIO_CLOCK = IOP_CLOCK;
        public const ulong SIO2_CLOCK = IOP_CLOCK;
        public const ulong DEV9_CLOCK = IOP_CLOCK;
        public const ulong USB_CLOCK = 48_000_000ul;
        public const ulong HOST_CLOCK = 10_000_000ul;

        public const ulong NTSC_FRAMES_PER_SECOND = GS_FRAME_CLOCK;
        public const ulong NTSC_FIELDS_PER_FRAME = 2ul;
        public const ulong NTSC_SCANLINES_PER_FRAME = 525ul;
        public const ulong NTSC_VISIBLE_SCANLINES = 480ul;

        public const ulong EE_CYCLES_PER_FRAME = EE_CLOCK / NTSC_FRAMES_PER_SECOND;
        public const ulong EE_CYCLES_PER_SCANLINE = EE_CYCLES_PER_FRAME / NTSC_SCANLINES_PER_FRAME;
        public const ulong EE_CYCLES_PER_FIELD = EE_CYCLES_PER_FRAME / NTSC_FIELDS_PER_FRAME;
        public const ulong NTSC_VISIBLE_SCANLINES_PER_FIELD = NTSC_VISIBLE_SCANLINES / NTSC_FIELDS_PER_FRAME;
        public const ulong EE_CYCLES_PER_VISIBLE_FIELD = EE_CYCLES_PER_SCANLINE * NTSC_VISIBLE_SCANLINES_PER_FIELD;
        public const ulong GS_SCANLINE_CLOCK = NTSC_FRAMES_PER_SECOND * NTSC_SCANLINES_PER_FRAME;
        public const ulong GS_CYCLES_PER_FRAME = GS_CLOCK / NTSC_FRAMES_PER_SECOND;
        public const ulong GS_CYCLES_PER_SCANLINE = GS_CYCLES_PER_FRAME / NTSC_SCANLINES_PER_FRAME;
        public const ulong GS_CYCLES_PER_FIELD = GS_CYCLES_PER_FRAME / NTSC_FIELDS_PER_FRAME;
        public const ulong IOP_CYCLES_PER_EE_CYCLE_NUMERATOR = 1ul;
        public const ulong IOP_CYCLES_PER_EE_CYCLE_DENOMINATOR = 8ul;

        // Host time in HOST_CLOCK (100 ns) ticks from the performance counter, which the
        // system time read goes through anyway before converting it.
        private static readonly double HostTickScale = (double)HOST_CLOCK / System.Diagnostics.Stopwatch.Frequency;
        private static readonly bool HostTicksNative = (ulong)System.Diagnostics.Stopwatch.Frequency == HOST_CLOCK;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static long HostNow()
        {
            long t = System.Diagnostics.Stopwatch.GetTimestamp();
            return HostTicksNative ? t : (long)(t * HostTickScale);
        }

        private static readonly long[] lastHostTicks = new long[(int)CycleProcessor.Count];
        private static long tickHostTicks;
        private static readonly ulong[] remainders = new ulong[(int)CycleProcessor.Count];
        private static readonly ulong[] emulatedRemainders = new ulong[(int)CycleProcessor.Count * (int)CycleProcessor.Count];

        static CycleClock()
        {
            Reset();
        }

        internal static void WriteState(System.IO.BinaryWriter writer)
        {
            foreach (ulong value in remainders) writer.Write(value);
            foreach (ulong value in emulatedRemainders) writer.Write(value);
        }

        internal static void ReadState(System.IO.BinaryReader reader)
        {
            for (int i = 0; i < remainders.Length; i++) remainders[i] = reader.ReadUInt64();
            for (int i = 0; i < emulatedRemainders.Length; i++) emulatedRemainders[i] = reader.ReadUInt64();
            RebaseHostTime();
        }

        internal static void RebaseHostTime()
        {
            tickHostTicks = HostNow();
            Array.Fill(lastHostTicks, tickHostTicks);
        }

        public static void Reset()
        {
            long nowTicks = HostNow();
            tickHostTicks = nowTicks;

            for (int i = 0; i < (int)CycleProcessor.Count; i++)
            {
                lastHostTicks[i] = nowTicks;
                remainders[i] = 0;
            }

            Array.Clear(emulatedRemainders, 0, emulatedRemainders.Length);
        }

        public static void Start()
        {
            // Start runs on the emulation thread (TimedRun), which is the thread a native
            // hang would be stuck on.
            // A blocking full collection of this heap measured 57 ms: a visible hitch every
            // time one lands. Sustained low latency keeps full collections in the background
            // (concurrent) unless the process is genuinely short of memory.
            System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.SustainedLowLatency;
            Reset();
        }

        public static void Reset(CycleProcessor processor)
        {
            int index = (int)processor;
            if ((uint)index >= (uint)CycleProcessor.Count)
                return;

            lastHostTicks[index] = HostNow();
            remainders[index] = 0;

            int count = (int)CycleProcessor.Count;
            for (int i = 0; i < count; i++)
            {
                emulatedRemainders[(index * count) + i] = 0;
                emulatedRemainders[(i * count) + index] = 0;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint ElapsedCycles(CycleProcessor processor)
        {
            int index = (int)processor;
            if ((uint)index >= (uint)CycleProcessor.Count)
                return 0;

            ulong elapsedHostTicks = ElapsedHostTicks(index);
            return CalcCycles(elapsedHostTicks, ClockHz(processor), HOST_CLOCK, ref remainders[index]);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint PeekCycles(CycleProcessor processor)
        {
            int index = (int)processor;
            if ((uint)index >= (uint)CycleProcessor.Count)
                return 0;

            ulong elapsedHostTicks = PeekHostTicks(index);
            ulong remainder = remainders[index];
            return CalcCycles(elapsedHostTicks, ClockHz(processor), HOST_CLOCK, ref remainder);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint EmulatedCycles(CycleProcessor sourceProcessor, CycleProcessor processor, ulong cycles)
        {
            int sourceIndex = (int)sourceProcessor;
            int destIndex = (int)processor;
            if ((uint)sourceIndex >= (uint)CycleProcessor.Count || (uint)destIndex >= (uint)CycleProcessor.Count)
                return 0;

            if (cycles == 0)
                return 0;

            ulong sourceClock = ClockHz(sourceProcessor);
            ulong destClock = ClockHz(processor);
            if (sourceClock == 0 || destClock == 0)
                return 0;

            if (sourceClock == destClock)
                return cycles > uint.MaxValue ? uint.MaxValue : (uint)cycles;

            int remainderIndex = (sourceIndex * (int)CycleProcessor.Count) + destIndex;
            return CalcCycles(cycles, destClock, sourceClock, ref emulatedRemainders[remainderIndex]);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint ElapsedEmulatedCycles(CycleProcessor sourceProcessor, CycleProcessor processor)
        {
            uint sourceCycles = ElapsedCycles(sourceProcessor);
            return EmulatedCycles(sourceProcessor, processor, sourceCycles);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint ElapsedEmulatedCycles(CycleProcessor sourceProcessor, CycleProcessor processor, ulong sourceCycles)
        {
            return EmulatedCycles(sourceProcessor, processor, sourceCycles);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint ElapsedEmulatedCycles(CycleProcessor processor, ulong processorCycles)
        {
            if (ClockHz(processor) == 0 || processorCycles == 0)
                return 0;

            return processorCycles > uint.MaxValue ? uint.MaxValue : (uint)processorCycles;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint ElapsedRefreshSynchronizedCycles(CycleProcessor processor, ulong retiredCycles)
        {
            int index = (int)processor;
            if ((uint)index >= (uint)CycleProcessor.Count || retiredCycles == 0)
                return 0;

            return ElapsedCycles(processor);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ulong ClockHz(CycleProcessor processor)
        {
            return processor switch
            {
                CycleProcessor.EE => EE_CLOCK,
                CycleProcessor.IOP => IOP_CLOCK,
                CycleProcessor.CDVD => CDVD_CLOCK,
                CycleProcessor.EEDMAC => EE_DMAC_CLOCK,
                CycleProcessor.IOPDMAC => IOP_DMAC_CLOCK,
                CycleProcessor.GS => GS_CLOCK,
                CycleProcessor.GSFrame => GS_FRAME_CLOCK,
                CycleProcessor.GSField => GS_FIELD_CLOCK,
                CycleProcessor.GSScanline => GS_SCANLINE_CLOCK,
                CycleProcessor.VU0 => VU0_CLOCK,
                CycleProcessor.VU1 => VU1_CLOCK,
                CycleProcessor.VIF0 => VIF0_CLOCK,
                CycleProcessor.VIF1 => VIF1_CLOCK,
                CycleProcessor.GIF => GIF_CLOCK,
                CycleProcessor.IPU => IPU_CLOCK,
                CycleProcessor.SPU2 => SPU2_CLOCK,
                CycleProcessor.SPU2Sample => SPU2_SAMPLE_CLOCK,
                CycleProcessor.SIF => SIF_CLOCK,
                CycleProcessor.SIO => SIO_CLOCK,
                CycleProcessor.SIO2 => SIO2_CLOCK,
                CycleProcessor.DEV9 => DEV9_CLOCK,
                CycleProcessor.USB => USB_CLOCK,
                _ => 0
            };
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ulong VideoRefreshHz(CycleVideoMode mode)
        {
            return mode switch
            {
                CycleVideoMode.PAL => PAL_FIELD_CLOCK,
                _ => GS_FIELD_CLOCK
            };
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double VideoRefreshScale(CycleVideoMode mode)
        {
            return (double)VideoRefreshHz(mode) / GS_FRAME_CLOCK;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint CalcCyclesForFrequency(ulong elapsedHostTicks, ulong frequencyHz, ref ulong remainder)
        {
            return CalcCycles(elapsedHostTicks, frequencyHz, HOST_CLOCK, ref remainder);
        }

        // Real hardware's EE clock is a fixed oscillator -- a slow tick (e.g. VU1
        // interpreting a pathologically long microprogram loop) just makes that one
        // frame take longer in wall-clock time, then continues at the same fixed
        // rate. Handing out cycles proportional to UNBOUNDED real elapsed time
        // instead does the opposite: one slow tick inflates the next tick's cycle
        // budget, which can dispatch another slow VU1 call (e.g. another MSCALF
        // hitting the same long loop), consuming more real time, inflating the
        // NEXT budget further -- a genuine runaway feedback loop with no hardware
        // equivalent. Cap the real-time window this converts from so a single slow
        // tick can never produce a multi-frame compensating burst; ordinary host
        // scheduling jitter (a few ms) still gets normal catch-up untouched.
        private const long MaxElapsedHostTicksPerCall = 1_000_000; // 100ms at HOST_CLOCK=10,000,000/s

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong ElapsedHostTicks(int index)
        {
            // One host clock read per scheduler tick: the slice samples one domain (the
            // CDVD real-time clock).
            long nowTicks = tickHostTicks = HostNow();
            long elapsedTicks = nowTicks - lastHostTicks[index];

            if (elapsedTicks <= 0)
                return 0;

            lastHostTicks[index] = nowTicks;
            if (elapsedTicks > MaxElapsedHostTicksPerCall)
                elapsedTicks = MaxElapsedHostTicksPerCall;
            return (ulong)elapsedTicks;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong PeekHostTicks(int index)
        {
            long elapsedTicks = HostNow() - lastHostTicks[index];
            if (elapsedTicks <= 0)
                return 0ul;
            return elapsedTicks > MaxElapsedHostTicksPerCall ? (ulong)MaxElapsedHostTicksPerCall : (ulong)elapsedTicks;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint CalcCycles(ulong elapsedHostTicks, ulong frequencyHz, ulong hostClockHz, ref ulong remainder)
        {
            if (elapsedHostTicks == 0 || frequencyHz == 0 || hostClockHz == 0)
                return 0;

            ulong wholeSeconds = elapsedHostTicks / hostClockHz;
            ulong partialHostTicks = elapsedHostTicks % hostClockHz;

            ulong cycles = 0;
            if (wholeSeconds != 0)
            {
                if (wholeSeconds > uint.MaxValue / frequencyHz)
                    cycles = uint.MaxValue;
                else
                    cycles = wholeSeconds * frequencyHz;
            }

            ulong scaledPartial = remainder + (partialHostTicks * frequencyHz);
            ulong partialCycles = scaledPartial / hostClockHz;

            cycles = cycles > uint.MaxValue - partialCycles
                ? uint.MaxValue
                : cycles + partialCycles;
            remainder = scaledPartial % hostClockHz;

            return cycles > uint.MaxValue ? uint.MaxValue : (uint)cycles;
        }
    }
}
