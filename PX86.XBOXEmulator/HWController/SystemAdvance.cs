using System.Diagnostics;

namespace PX86.XBOXEmulator.HWController
{
    public sealed partial class HWController
    {
        public unsafe int SystemAdvance(int cycles)
        {
            bool metrics = SystemMetrics.Timed;
            long phase = metrics ? Stopwatch.GetTimestamp() : 0;

            lpc.Advance(cycles);
            if (metrics)
                phase = SystemMetrics.Mark(ref SystemMetrics.Lpc, -1, phase);
            pit.Advance(cycles);
            if (metrics)
                phase = SystemMetrics.Mark(ref SystemMetrics.Pit, -1, phase);
            rtc.Advance(cycles);
            if (metrics)
                phase = SystemMetrics.Mark(ref SystemMetrics.Rtc, -1, phase);
            smbus.Advance(cycles);
            if (metrics)
                phase = SystemMetrics.Mark(ref SystemMetrics.Smbus, -1, phase);

            ide.Advance(cycles);
            if (metrics)
                phase = SystemMetrics.Mark(ref SystemMetrics.Ide, -1, phase);

            int apuResult = apu.Advance(cycles);
            if (metrics)
                phase = SystemMetrics.Mark(ref SystemMetrics.Apu, -1, phase);
            if (apuResult < 0) { LastError = apu.LastError; return apuResult; }

            int ac97Result = ac97.Advance(cycles);
            if (metrics)
                phase = SystemMetrics.Mark(ref SystemMetrics.Ac97, -1, phase);
            if (ac97Result < 0) { LastError = ac97.LastError; return ac97Result; }
            int usbResult = usb0.Advance(cycles, (pci.USB0Command & 4) != 0);
            if (usbResult < 0) { LastError = usb0.LastError; return usbResult; }
            usbResult = usb1.Advance(cycles, (pci.USB1Command & 4) != 0);
            if (usbResult < 0) { LastError = usb1.LastError; return usbResult; }
            if (metrics)
                SystemMetrics.Mark(ref SystemMetrics.Hw, -1, phase);
            if (lpc.SMI)
            {
                LastError = "Xbox MCPX: SMI asserted; CPU system-management mode is unavailable.";
                return -2;
            }
            switch (smbus.smc.PowerRequest)
            {
                case 1: return ResetRequested;
                case 0x40: return PowerCycleRequested;
                case 0x80: return PowerOffRequested;
            }
            switch (smbus.smc.WatchdogExpired)
            {
                case true when smbus.smc.BootFailures >= 3:
                    LastError = "Xbox SMC: three boot attempts failed (FRAG)."; return BootFailed;
                case true: return ResetRequested;
                default: return 0;
            }
        }
    }
}
