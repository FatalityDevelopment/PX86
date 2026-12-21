namespace PX86.SEGADreamcastEmulator.HWController
{
    // Bus state controller, refresh timer and the 16-bit port A.
    public sealed unsafe partial class Bsc
    {
        public static Bsc instance = null!;
        private readonly HWController hw;

        public Bsc(HWController HW)
        {
            hw = HW;
            instance = this;
        }

        private uint bcr1, wcr1, wcr2, wcr3, mcr, pctra, pctrb;
        internal ushort rtcsr;
        private ushort bcr2, pcr, rtcor, pdtra, pdtrb, gpioic;
        private ushort rtcnt, rfcr;
        private ulong refreshBase;

        // Port A pins 8-9 carry the A/V cable type: 0 VGA, 2 RGB, 3 composite.
        public int CableType = 3;

        public void Reset()
        {
            bcr1 = wcr1 = wcr2 = wcr3 = mcr = pctra = pctrb = 0;
            wcr1 = 0x77777777u;
            wcr2 = 0xFFFEEFFFu;
            wcr3 = 0x07777777u;
            bcr2 = 0x3FFC;
            pcr = rtcsr = rtcor = pdtra = pdtrb = gpioic = 0;
            rtcnt = rfcr = 0;
            refreshBase = 0;
        }

        // RTCNT counts CKIO/4..CKIO/4096 and clears on matching RTCOR; each match
        // advances RFCR. Both are derived from the SH4 clock.
        private static readonly int[] RefreshShift = [0, 2, 4, 6, 8, 10, 11, 12];

        private void SyncRefresh()
        {
            uint cks = (uint)(rtcsr >> 3) & 7;
            ulong now = hw.sh4.runState->Cycle;
            if (cks == 0) { refreshBase = now; return; }
            ulong div = Cpg.BusDivider << RefreshShift[cks];
            ulong ticks = (now - refreshBase) / div;
            if (ticks == 0) return;
            refreshBase += ticks * div;
            ulong period = (ulong)rtcor + 1;
            ulong total = rtcnt + ticks;
            ulong matches = rtcnt <= rtcor ? (total >= period ? 1 + (total - period) / period : 0) : 0;
            rtcnt = matches != 0 ? (ushort)((total - period) % period) : (ushort)(total & 0xFF);
            if (matches != 0)
            {
                rtcsr |= 0x80; // CMF
                rfcr = (ushort)((rfcr + matches) & 0x3FF);
            }
        }


        // Port A wiring: PA0 and PA1 are tied together; PA8/PA9 read the cable;
        // other inputs follow their pull-ups.
        private ushort ReadPortA()
        {
            uint result = 0;
            for (int pin = 0; pin < 16; pin++)
            {
                bool output = ((pctra >> (pin * 2)) & 1) != 0;
                bool pullUp = ((pctra >> (pin * 2 + 1)) & 1) == 0;
                bool level;
                if (output)
                    level = ((pdtra >> pin) & 1) != 0;
                else if (pin is 8 or 9)
                    level = ((CableType >> (pin - 8)) & 1) != 0;
                else if (pin is 0 or 1)
                {
                    int other = pin ^ 1;
                    bool otherOutput = ((pctra >> (other * 2)) & 1) != 0;
                    bool otherPullUp = ((pctra >> (other * 2 + 1)) & 1) == 0;
                    level = otherOutput ? ((pdtra >> other) & 1) != 0 : pullUp || otherPullUp;
                }
                else
                    level = pullUp;
                if (level) result |= 1u << pin;
            }
            return (ushort)result;
        }


        public int Read(uint address, int bits, out uint value)
        {
            value = 0;
            switch (address)
            {
                case 0xFF800000 when bits == 32: value = bcr1; return 0;
                case 0xFF800004 when bits == 16: value = bcr2; return 0;
                case 0xFF800008 when bits == 32: value = wcr1; return 0;
                case 0xFF80000C when bits == 32: value = wcr2; return 0;
                case 0xFF800010 when bits == 32: value = wcr3; return 0;
                case 0xFF800014 when bits == 32: value = mcr; return 0;
                case 0xFF800018 when bits == 16: value = pcr; return 0;
                case 0xFF80001C when bits == 16: SyncRefresh(); value = rtcsr; return 0;
                case 0xFF800020 when bits == 16: SyncRefresh(); value = rtcnt; return 0;
                case 0xFF800024 when bits == 16: value = rtcor; return 0;
                case 0xFF800028 when bits == 16: SyncRefresh(); value = rfcr; return 0;
                case 0xFF80002C when bits == 32: value = pctra; return 0;
                case 0xFF800030 when bits == 16: value = ReadPortA(); return 0;
                case 0xFF800040 when bits == 32: value = pctrb; return 0;
                case 0xFF800044 when bits == 16: value = pdtrb; return 0;
                case 0xFF800048 when bits == 16: value = gpioic; return 0;
            }
            return hw.Fail($"SH4 on-chip read {address:X8} ({bits}-bit) is not implemented.");
        }

        public int Write(uint address, int bits, uint value)
        {
            // SDRAM mode registers: the data is carried on the address bus.
            if ((address & 0xFFFF0000u) is 0xFF900000u or 0xFF940000u)
                return bits == 8 ? 0 : hw.Fail($"SH4 on-chip write {address:X8} ({bits}-bit) is not implemented.");
            switch (address)
            {
                case 0xFF800000 when bits == 32: bcr1 = value; return 0;
                case 0xFF800004 when bits == 16: bcr2 = (ushort)value; return 0;
                case 0xFF800008 when bits == 32: wcr1 = value; return 0;
                case 0xFF80000C when bits == 32: wcr2 = value; return 0;
                case 0xFF800010 when bits == 32: wcr3 = value; return 0;
                case 0xFF800014 when bits == 32: mcr = value; return 0;
                case 0xFF800018 when bits == 16: pcr = (ushort)value; return 0;
                case 0xFF80001C when bits == 16:
                    if ((value >> 8) != 0xA5) return 0;
                    SyncRefresh();
                    // CMF/OVF: writing 0 clears, 1 keeps.
                    rtcsr = (ushort)((value & 0x7F) | (rtcsr & value & 0x80));
                    hw.intc.CheckInterrupt();
                    return 0;
                case 0xFF800020 when bits == 16:
                    if ((value >> 8) != 0xA5) return 0;
                    SyncRefresh();
                    rtcnt = (ushort)(value & 0xFF);
                    return 0;
                case 0xFF800024 when bits == 16:
                    if ((value >> 8) != 0xA5) return 0;
                    SyncRefresh();
                    rtcor = (ushort)(value & 0xFF);
                    return 0;
                case 0xFF800028 when bits == 16:
                    if ((value >> 10) != 0x29) return 0;
                    SyncRefresh();
                    rfcr = (ushort)(value & 0x3FF);
                    return 0;
                case 0xFF80002C when bits == 32: pctra = value; return 0;
                case 0xFF800030 when bits == 16: pdtra = (ushort)value; return 0;
                case 0xFF800040 when bits == 32: pctrb = value; return 0;
                case 0xFF800044 when bits == 16: pdtrb = (ushort)value; return 0;
                case 0xFF800048 when bits == 16:
                    // Pin-change interrupts: the port A inputs (cable type) never change.
                    gpioic = (ushort)value;
                    return 0;
            }
            return hw.Fail($"SH4 on-chip write {address:X8} ({bits}-bit) is not implemented.");
        }
        }
}
