using SH4Processor = PX86.SEGADreamcastEmulator.SH4.SH4;

namespace PX86.SEGADreamcastEmulator.HWController
{
    public sealed unsafe partial class Intc
    {
        public static Intc instance = null!;
        private readonly HWController hw;

        public Intc(HWController HW)
        {
            hw = HW;
            instance = this;
        }

        private ushort icr, ipra, iprb, iprc;
        // Encoded IRL input from Holly (15 = no request).
        internal int irl = 15;

        public void Reset()
        {
            icr = ipra = iprb = iprc = 0;
            irl = 15;
            hw.sh4.runState->PendingLevel = 0;
            hw.sh4.runState->PendingCode = 0;
        }

        // The 16-bit registers decode without address bit 1: each also answers 2 bytes higher.
        public int Read(uint address, int bits, out uint value)
        {
            value = 0;
            address &= ~2u;
            if (bits != 16) return hw.Fail($"SH4 on-chip read {address:X8} ({bits}-bit) is not implemented.");
            switch (address)
            {
                case 0xFFD00000: value = icr; return 0;
                case 0xFFD00004: value = ipra; return 0;
                case 0xFFD00008: value = iprb; return 0;
                case 0xFFD0000C: value = iprc; return 0;
            }
            return hw.Fail($"SH4 on-chip read {address:X8} ({bits}-bit) is not implemented.");
        }

        public int Write(uint address, int bits, uint value)
        {
            address &= ~2u;
            if (bits != 16) return hw.Fail($"SH4 on-chip write {address:X8} ({bits}-bit) is not implemented.");
            switch (address)
            {
                case 0xFFD00000:
                    // IRLM=1 (independent IRL pins) and NMI edge/block controls.
                    icr = (ushort)(value & 0x4380u);
                    break;
                case 0xFFD00004: ipra = (ushort)value; break;
                case 0xFFD00008: iprb = (ushort)(value & 0xFFF0u); break;
                case 0xFFD0000C: iprc = (ushort)value; break;
                default: return hw.Fail($"SH4 on-chip write {address:X8} ({bits}-bit) is not implemented.");
            }
            CheckInterrupt();
            return 0;
        }

        // Highest-priority request; equal priorities resolve in source order.
        // GPIO, RTC and the SCI/SCIF receivers never request (no inputs are wired).
        public void CheckInterrupt()
        {
            int level = 0;
            uint code = 0;
            if (irl < 15)
            {
                if ((icr & 0x80u) == 0) { level = 15 - irl; code = 0x200u + (uint)irl * 0x20u; }
                // Independent mode: each low IRL pin is its own request (IRL0 highest).
                else if ((irl & 1) == 0) { level = 13; code = 0x240; }
                else if ((irl & 2) == 0) { level = 10; code = 0x2A0; }
                else if ((irl & 4) == 0) { level = 7; code = 0x300; }
                else if ((irl & 8) == 0) { level = 4; code = 0x360; }
            }
            int tmu0 = (ipra >> 12) & 15, tmu1 = (ipra >> 8) & 15, tmu2 = (ipra >> 4) & 15;
            int wdt = (iprb >> 12) & 15, refresh = (iprb >> 8) & 15, sci = (iprb >> 4) & 15;
            int dmac = (iprc >> 8) & 15, scif = (iprc >> 4) & 15;
            if (dmac > level)
            {
                for (int ch = 0; ch < 4; ch++)
                    if ((hw.dmac.chcr[ch] & 6u) == 6u) { level = dmac; code = 0x640u + (uint)ch * 0x20u; break; }
                if (dmac > level && (hw.dmac.dmaor & 4u) != 0) { level = dmac; code = 0x6C0; }
            }
            if (tmu0 > level && (hw.timers.timers[0].Control & 0x120u) == 0x120u) { level = tmu0; code = 0x400; }
            if (tmu1 > level && (hw.timers.timers[1].Control & 0x120u) == 0x120u) { level = tmu1; code = 0x420; }
            if (tmu2 > level)
            {
                if ((hw.timers.timers[2].Control & 0x120u) == 0x120u) { level = tmu2; code = 0x440; }
                else if ((hw.timers.timers[2].Control & 0x300u) == 0x300u) { level = tmu2; code = 0x460; }
            }
            if (sci > level)
            {
                if ((hw.serial.scscr1 & 0x80) != 0 && (hw.serial.scssr1 & 0x80) != 0) { level = sci; code = 0x520; }
                else if ((hw.serial.scscr1 & 0x04) != 0 && (hw.serial.scssr1 & 0x04) != 0) { level = sci; code = 0x540; }
            }
            if (scif > level && (hw.serial.scscr2 & 0x80) != 0 && (hw.serial.scfsr2 & 0x20) != 0) { level = scif; code = 0x760; }
            if (wdt > level && (hw.cpg.wtcsr & 0x48) == 0x08) { level = wdt; code = 0x560; }
            if (refresh > level && (hw.bsc.rtcsr & 0xC0) == 0xC0) { level = refresh; code = 0x580; }
            // RTC: alarm (AF+AIE), periodic (PEF with a period selected), carry (CF+CIE).
            int rtc = ipra & 15;
            if (rtc > level)
            {
                if ((hw.rtc.rcr1 & 0x09) == 0x09) { level = rtc; code = 0x480; }
                else if ((hw.rtc.rcr2 & 0x80) != 0 && (hw.rtc.rcr2 & 0x70) != 0) { level = rtc; code = 0x4A0; }
                else if ((hw.rtc.rcr1 & 0x90) == 0x90) { level = rtc; code = 0x4C0; }
            }
            // UBC user break after an instruction (PCBA / operand access): above every mask.
            if (hw.ubc.userBreakPending) { level = 16; code = Ubc.UserBreakCode; }
            hw.sh4.runState->PendingLevel = level;
            hw.sh4.runState->PendingCode = code;
            uint sr = hw.sh4.GPr[SH4Processor.SR].u32;
            hw.sh4.runState->pendingInterrupt = (sr & SH4Processor.SR_BL) == 0 && level > (int)((sr >> 4) & 15u);
        }
        }
}
