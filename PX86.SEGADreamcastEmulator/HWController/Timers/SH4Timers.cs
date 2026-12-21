namespace PX86.SEGADreamcastEmulator.HWController
{
    // Three 32-bit down counters on Pφ. Counts are derived from the SH4 clock;
    // underflow events are scheduled only while an interrupt is enabled.
    public sealed unsafe partial class SH4Timers
    {
        public static SH4Timers instance = null!;
        private readonly HWController hw;

        public SH4Timers(HWController HW)
        {
            hw = HW;
            instance = this;
            for (int i = 0; i < 3; i++)
            {
                int ch = i;
                hw.events.Register(HardwareEvent.Timer0 + ch, due => Underflow(ch));
            }
        }

        internal struct TimerChannel
        {
            public uint Constant;    // TCOR
            public uint Control;     // TCR
            public uint Count;       // TCNT at BaseCycle
            public ulong BaseCycle;
            public bool Running;
        }

        internal readonly TimerChannel[] timers = new TimerChannel[3];
        private byte tocr, tstr;
        private uint tcpr2;

        public void Reset()
        {
            for (int i = 0; i < 3; i++)
            {
                timers[i] = default;
                timers[i].Constant = timers[i].Count = 0xFFFFFFFFu;
                hw.events.Schedule(HardwareEvent.Timer0 + i, HardwareEventScheduler.Never);
            }
            tocr = tstr = 0;
            tcpr2 = 0;
        }

        // SH4 clocks per count: Pφ/4 .. Pφ/1024, the RTC output (16.384 kHz), and the
        // external TCLK input, which is not connected (0: the channel does not count).
        private static readonly ulong[] TimerDivider = [16, 64, 256, 1024, 4096, 12207, 0, 0];

        // An underflow only matters to the machine while it raises an interrupt.
        private void ScheduleUnderflow(int ch)
        {
            ref TimerChannel t = ref timers[ch];
            ulong div = TimerDivider[t.Control & 7];
            hw.events.Schedule(HardwareEvent.Timer0 + ch, !t.Running || (t.Control & 0x120u) != 0x20u || div == 0
                ? HardwareEventScheduler.Never : t.BaseCycle + ((ulong)t.Count + 1) * div);
        }

        // An underflow interrupt came due during the slice.
        private void Underflow(int ch)
        {
            SyncTimer(ch);
            hw.intc.CheckInterrupt();
            ScheduleUnderflow(ch);
        }

        // Bring TCNT/UNF up to the current cycle.
        private void SyncTimer(int ch)
        {
            ref TimerChannel t = ref timers[ch];
            if (!t.Running) return;
            ulong div = TimerDivider[t.Control & 7];
            ulong now = hw.sh4.runState->Cycle;
            if (div == 0) { t.BaseCycle = now; return; }
            ulong ticks = (now - t.BaseCycle) / div;
            if (ticks == 0) return;
            t.BaseCycle += ticks * div;
            if (ticks <= t.Count)
                t.Count -= (uint)ticks;
            else
            {
                ulong after = ticks - t.Count - 1;
                ulong period = (ulong)t.Constant + 1;
                t.Count = (uint)(t.Constant - after % period);
                t.Control |= 0x100u;
            }
        }


        public int Read(uint address, int bits, out uint value)
        {
            value = 0;
            switch (address)
            {
                case 0xFFD80000 when bits == 8: value = tocr; return 0;
                case 0xFFD80004 when bits == 8: value = tstr; return 0;
                case 0xFFD8002C when bits == 32: value = tcpr2; return 0;
            }
            uint offset = address - 0xFFD80008u;
            if (offset < 0x24u)
            {
                int ch = (int)(offset / 12);
                SyncTimer(ch);
                switch (offset % 12)
                {
                    case 0 when bits == 32: value = timers[ch].Constant; return 0;
                    case 4 when bits == 32: value = timers[ch].Count; return 0;
                    case 8 when bits == 16: value = timers[ch].Control; return 0;
                }
            }
            return hw.Fail($"SH4 on-chip read {address:X8} ({bits}-bit) is not implemented.");
        }

        public int Write(uint address, int bits, uint value)
        {
            switch (address)
            {
                case 0xFFD80000 when bits == 8:
                    tocr = (byte)(value & 1);
                    return 0;
                case 0xFFD80004 when bits == 8:
                    for (int ch = 0; ch < 3; ch++)
                    {
                        bool run = (value & (1u << ch)) != 0;
                        SyncTimer(ch);
                        if (run && !timers[ch].Running)
                            timers[ch].BaseCycle = hw.sh4.runState->Cycle;
                        timers[ch].Running = run;
                        ScheduleUnderflow(ch);
                    }
                    tstr = (byte)(value & 7);
                    hw.intc.CheckInterrupt();
                    return 0;
            }
            uint offset = address - 0xFFD80008u;
            if (offset < 0x24u)
            {
                int ch = (int)(offset / 12);
                SyncTimer(ch);
                ref TimerChannel t = ref timers[ch];
                switch (offset % 12)
                {
                    case 0 when bits == 32:
                        t.Constant = value;
                        break;
                    case 4 when bits == 32:
                        t.Count = value;
                        t.BaseCycle = hw.sh4.runState->Cycle;
                        break;
                    case 8 when bits == 16:
                    {
                        uint mask = ch == 2 ? 0x03FFu : 0x013Fu;
                        // UNF/ICPF can only be cleared by software.
                        uint flags = t.Control & value & 0x300u;
                        uint next = (value & mask & ~0x300u) | flags;
                        if (((next ^ t.Control) & 7u) != 0)
                            t.BaseCycle = hw.sh4.runState->Cycle;
                        // Channel 2 input capture (ICPE) needs TCLK edges, which never arrive.
                        t.Control = next;
                        break;
                    }
                    default:
                        return hw.Fail($"SH4 on-chip write {address:X8} ({bits}-bit) is not implemented.");
                }
                ScheduleUnderflow(ch);
                hw.intc.CheckInterrupt();
                return 0;
            }
            return hw.Fail($"SH4 on-chip write {address:X8} ({bits}-bit) is not implemented.");
        }
        }
}
