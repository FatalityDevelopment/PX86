namespace PX86.SEGADreamcastEmulator.HWController
{
    // Clock pulse generator, standby control and the watchdog timer.
    public sealed unsafe partial class Cpg
    {
        public static Cpg instance = null!;
        private readonly HWController hw;

        public Cpg(HWController HW)
        {
            hw = HW;
            instance = this;
            hw.events.Register(HardwareEvent.Watchdog, WatchdogOverflow);
        }

        // Peripheral clock Pφ = 50 MHz = SH4 clock / 4; bus clock CKIO = SH4 / 2.
        public const ulong PeripheralDivider = 4;
        public const ulong BusDivider = 2;

        private ushort frqcr;
        private byte stbcr, stbcr2, wtcnt;
        internal byte wtcsr;
        private ulong watchdogBase;
        private ulong wdtDue
        {
            get => hw.events.DueAt(HardwareEvent.Watchdog);
            set => hw.events.Schedule(HardwareEvent.Watchdog, value);
        }

        public void Reset()
        {
            frqcr = 0x0E0A;
            stbcr = stbcr2 = 0;
            wtcnt = wtcsr = 0;
            watchdogBase = 0;
            wdtDue = ulong.MaxValue;
        }

        private static readonly int[] WatchdogShift = [5, 6, 7, 8, 9, 10, 11, 12];

        private void ScheduleWatchdog() =>
            wdtDue = (wtcsr & 0x80) == 0 ? ulong.MaxValue : watchdogBase + (ulong)(0x100 - wtcnt) * (PeripheralDivider << WatchdogShift[wtcsr & 7]);

        // The watchdog overflow that came due during the slice.
        private void WatchdogOverflow(ulong due)
        {
            SyncWatchdog();
            if ((wtcsr & 0x50) == 0x50)
            {
                // Watchdog mode overflow: RSTS selects a power-on or manual reset of the
                // SH4; WOVF stays set for the reset handler to find.
                bool manual = (wtcsr & 0x20) != 0;
                int externalIrl = hw.intc.irl;   // Holly keeps driving its request lines
                hw.sh4.Reset();
                if (!manual) hw.ResetOnChip();
                hw.intc.irl = externalIrl;
                wtcsr = (byte)((manual ? 0x20 : 0) | 0x10);
                wtcnt = 0;
                wdtDue = ulong.MaxValue;
                hw.ccn.Expevt = manual ? 0x020u : 0x000u;
                Debugger.Debugger.ReapplyBreakpoints();
                hw.intc.CheckInterrupt();
                return;
            }
            hw.intc.CheckInterrupt();
            ScheduleWatchdog();
        }

        private void SyncWatchdog()
        {
            ulong now = hw.sh4.runState->Cycle;
            if ((wtcsr & 0x80) == 0) { watchdogBase = now; return; }
            ulong clocks = PeripheralDivider << WatchdogShift[wtcsr & 7];
            ulong ticks = (now - watchdogBase) / clocks;
            if (ticks == 0) return;
            watchdogBase += ticks * clocks;
            ulong total = wtcnt + ticks;
            if (total > 0xFF)
                wtcsr |= (byte)((wtcsr & 0x40) != 0 ? 0x10 : 0x08); // WOVF / IOVF
            wtcnt = (byte)total;
        }

        public int Read(uint address, int bits, out uint value)
        {
            value = 0;
            switch (address)
            {
                case 0xFFC00000 when bits == 16: value = frqcr; return 0;
                case 0xFFC00004 when bits == 8: value = stbcr; return 0;
                case 0xFFC00008 when bits == 8: SyncWatchdog(); value = wtcnt; return 0;
                case 0xFFC0000C when bits == 8: SyncWatchdog(); value = wtcsr; return 0;
                case 0xFFC00010 when bits == 8: value = stbcr2; return 0;
            }
            return hw.Fail($"SH4 on-chip read {address:X8} ({bits}-bit) is not implemented.");
        }

        public int Write(uint address, int bits, uint value)
        {
            switch (address)
            {
                case 0xFFC00000 when bits == 16: frqcr = (ushort)(value & 0x0FFF); return 0;
                case 0xFFC00004 when bits == 8:
                    // STBY: SLEEP enters standby, which an interrupt ends as it ends sleep.
                    stbcr = (byte)value;
                    return 0;
                case 0xFFC00010 when bits == 8: stbcr2 = (byte)value; return 0;
                case 0xFFC00008 when bits == 16:
                    if ((value >> 8) != 0x5A) return 0;
                    SyncWatchdog();
                    wtcnt = (byte)value;
                    ScheduleWatchdog();
                    return 0;
                case 0xFFC0000C when bits == 16:
                {
                    if ((value >> 8) != 0xA5) return 0;
                    SyncWatchdog();
                    // WOVF/IOVF: write 0 clears.
                    byte flags = (byte)(wtcsr & value & 0x18);
                    wtcsr = (byte)((value & 0xE7) | flags);
                    ScheduleWatchdog();
                    hw.intc.CheckInterrupt();
                    return 0;
                }
            }
            return hw.Fail($"SH4 on-chip write {address:X8} ({bits}-bit) is not implemented.");
        }
        }
}
