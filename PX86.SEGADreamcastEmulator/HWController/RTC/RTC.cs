namespace PX86.SEGADreamcastEmulator.HWController
{
    // On-chip real-time clock (BCD calendar). Time advances in 1/256 s steps: R64CNT
    // counts at 128 Hz, and the periodic interrupt divides down from 256 Hz.
    public sealed unsafe partial class Rtc
    {
        public static Rtc instance = null!;
        private readonly HWController hw;

        public Rtc(HWController HW)
        {
            hw = HW;
            instance = this;
            hw.events.Register(HardwareEvent.RtcTick, Tick);
        }

        private const ulong RtcTickCycles = 200_000_000UL / 256UL;
        // Periodic interrupt period in 1/256 s steps for RCR2.PES 1-7.
        private static readonly uint[] RtcPeriod = [0, 1, 4, 16, 64, 128, 256, 512];
        private uint rtcSubTicks;
        // SH4 clock of the next RTC step while an RTC interrupt is enabled (MaxValue: none).
        private ulong rtcDue
        {
            get => hw.events.DueAt(HardwareEvent.RtcTick);
            set => hw.events.Schedule(HardwareEvent.RtcTick, value);
        }
        private byte r64cnt, rseccnt, rmincnt, rhrcnt, rwkcnt, rdaycnt, rmoncnt;
        private ushort ryrcnt;
        private byte rsecar, rminar, rhrar, rwkar, rdayar, rmonar;
        internal byte rcr1, rcr2;
        private ulong rtcBase;

        public void Reset()
        {
            r64cnt = rseccnt = rmincnt = rhrcnt = rwkcnt = 0;
            rdaycnt = rmoncnt = 1;
            ryrcnt = 0x2000;
            rsecar = rminar = rhrar = rwkar = rdayar = rmonar = 0;
            rcr1 = 0;
            rcr2 = 0x09;
            rtcBase = 0;
            rtcSubTicks = 0;
            rtcDue = ulong.MaxValue;
        }


        private void ScheduleTick() =>
            rtcDue = (rcr2 & 1) != 0 && ((rcr1 & 0x18) != 0 || (rcr2 & 0x70) != 0) ? rtcBase + RtcTickCycles : ulong.MaxValue;

        // The RTC step that came due during the slice.
        private void Tick(ulong due)
        {
            SyncRTC();
            hw.intc.CheckInterrupt();
            ScheduleTick();
        }

        private void SyncRTC()
        {
            ulong now = hw.sh4.runState->Cycle;
            if ((rcr2 & 1) == 0) { rtcBase = now; return; }
            ulong ticks = (now - rtcBase) / RtcTickCycles;
            rtcBase += ticks * RtcTickCycles;
            for (ulong t = 0; t < ticks; t++)
            {
                rtcSubTicks++;
                uint period = RtcPeriod[(rcr2 >> 4) & 7];
                if (period != 0 && rtcSubTicks % period == 0) rcr2 |= 0x80;   // PEF
                if ((rtcSubTicks & 1) != 0) continue;
                r64cnt = (byte)((r64cnt + 1) & 0x7F);
                if (r64cnt != 0) continue;
                rcr1 |= 0x80; // CF
                rseccnt = ((rseccnt & 0x0F) == 9 ? (byte)((rseccnt & 0xF0) + 0x10) : (byte)(rseccnt + 1));
                if (rseccnt >= 0x60)
                {
                    rseccnt = 0;
                    rmincnt = ((rmincnt & 0x0F) == 9 ? (byte)((rmincnt & 0xF0) + 0x10) : (byte)(rmincnt + 1));
                    if (rmincnt >= 0x60)
                    {
                        rmincnt = 0;
                        rhrcnt = ((rhrcnt & 0x0F) == 9 ? (byte)((rhrcnt & 0xF0) + 0x10) : (byte)(rhrcnt + 1));
                    }
                }
                // Alarm: every enabled (ENB) field equals its counter.
                if (((rsecar | rminar | rhrar | rwkar | rdayar | rmonar) & 0x80) != 0 &&
                    ((rsecar & 0x80) == 0 || (rsecar & 0x7F) == rseccnt) && ((rminar & 0x80) == 0 || (rminar & 0x7F) == rmincnt) &&
                    ((rhrar & 0x80) == 0 || (rhrar & 0x3F) == rhrcnt) && ((rwkar & 0x80) == 0 || (rwkar & 7) == rwkcnt) &&
                    ((rdayar & 0x80) == 0 || (rdayar & 0x3F) == rdaycnt) && ((rmonar & 0x80) == 0 || (rmonar & 0x1F) == rmoncnt))
                    rcr1 |= 0x01; // AF
                if (rseccnt != 0 || rmincnt != 0 || rhrcnt < 0x24) continue;
                rhrcnt = 0;
                rwkcnt = (byte)((rwkcnt + 1) % 7);
                int year = ((ryrcnt >> 12 & 15) * 1000 + (ryrcnt >> 8 & 15) * 100 + (ryrcnt >> 4 & 15) * 10 + (ryrcnt & 15)), month = ((rmoncnt >> 12 & 15) * 1000 + (rmoncnt >> 8 & 15) * 100 + (rmoncnt >> 4 & 15) * 10 + (rmoncnt & 15));
                int days = month == 2 ? (DateTime.IsLeapYear(Math.Clamp(year, 1, 9999)) ? 29 : 28) : month is 4 or 6 or 9 or 11 ? 30 : 31;
                rdaycnt = ((rdaycnt & 0x0F) == 9 ? (byte)((rdaycnt & 0xF0) + 0x10) : (byte)(rdaycnt + 1));
                if (((rdaycnt >> 12 & 15) * 1000 + (rdaycnt >> 8 & 15) * 100 + (rdaycnt >> 4 & 15) * 10 + (rdaycnt & 15)) <= days) continue;
                rdaycnt = 1;
                rmoncnt = ((rmoncnt & 0x0F) == 9 ? (byte)((rmoncnt & 0xF0) + 0x10) : (byte)(rmoncnt + 1));
                if (rmoncnt <= 0x12) continue;
                rmoncnt = 1;
                int next = year + 1;
                ryrcnt = (ushort)((next / 1000 % 10) << 12 | (next / 100 % 10) << 8 | (next / 10 % 10) << 4 | next % 10);
            }
        }


        public int Read(uint address, int bits, out uint value)
        {
            value = 0;
            SyncRTC();
            if (address == 0xFFC8001C)
            {
                if (bits != 16) return hw.Fail($"SH4 on-chip read {address:X8} ({bits}-bit) is not implemented.");
                value = ryrcnt;
                return 0;
            }
            if (bits != 8) return hw.Fail($"SH4 on-chip read {address:X8} ({bits}-bit) is not implemented.");
            switch (address)
            {
                case 0xFFC80000: value = r64cnt; return 0;
                case 0xFFC80004: value = rseccnt; return 0;
                case 0xFFC80008: value = rmincnt; return 0;
                case 0xFFC8000C: value = rhrcnt; return 0;
                case 0xFFC80010: value = rwkcnt; return 0;
                case 0xFFC80014: value = rdaycnt; return 0;
                case 0xFFC80018: value = rmoncnt; return 0;
                case 0xFFC80020: value = rsecar; return 0;
                case 0xFFC80024: value = rminar; return 0;
                case 0xFFC80028: value = rhrar; return 0;
                case 0xFFC8002C: value = rwkar; return 0;
                case 0xFFC80030: value = rdayar; return 0;
                case 0xFFC80034: value = rmonar; return 0;
                case 0xFFC80038: value = rcr1; return 0;
                case 0xFFC8003C: value = rcr2; return 0;
            }
            return hw.Fail($"SH4 on-chip read {address:X8} ({bits}-bit) is not implemented.");
        }

        public int Write(uint address, int bits, uint value)
        {
            SyncRTC();
            if (address == 0xFFC8001C)
            {
                if (bits != 16) return hw.Fail($"SH4 on-chip write {address:X8} ({bits}-bit) is not implemented.");
                ryrcnt = (ushort)value;
                return 0;
            }
            if (bits != 8) return hw.Fail($"SH4 on-chip write {address:X8} ({bits}-bit) is not implemented.");
            byte v = (byte)value;
            switch (address)
            {
                case 0xFFC80004: rseccnt = (byte)(v & 0x7F); return 0;
                case 0xFFC80008: rmincnt = (byte)(v & 0x7F); return 0;
                case 0xFFC8000C: rhrcnt = (byte)(v & 0x3F); return 0;
                case 0xFFC80010: rwkcnt = (byte)(v & 7); return 0;
                case 0xFFC80014: rdaycnt = (byte)(v & 0x3F); return 0;
                case 0xFFC80018: rmoncnt = (byte)(v & 0x1F); return 0;
                case 0xFFC80020: rsecar = v; return 0;
                case 0xFFC80024: rminar = v; return 0;
                case 0xFFC80028: rhrar = v; return 0;
                case 0xFFC8002C: rwkar = v; return 0;
                case 0xFFC80030: rdayar = v; return 0;
                case 0xFFC80034: rmonar = v; return 0;
                case 0xFFC80038:
                    // CF/AF: write 0 clears; CIE/AIE enable the carry and alarm interrupts.
                    rcr1 = (byte)((rcr1 & v & 0x81) | (v & 0x18));
                    break;
                case 0xFFC8003C:
                    // RESET (bit 1) clears the prescaler and R64CNT; PEF: write 0 clears.
                    if ((v & 2) != 0) { r64cnt = 0; rtcSubTicks = 0; rtcBase = hw.sh4.runState->Cycle; }
                    rcr2 = (byte)((v & 0xFD) & ~0x80 | (rcr2 & v & 0x80));
                    break;
                default:
                    return hw.Fail($"SH4 on-chip write {address:X8} ({bits}-bit) is not implemented.");
            }
            // An enabled RTC interrupt needs the clock stepped as time passes.
            ScheduleTick();
            hw.intc.CheckInterrupt();
            return 0;
        }
        }
}
