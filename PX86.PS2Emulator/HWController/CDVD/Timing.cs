using PX86;
using PX86.PS2Emulator.HWController.X86;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class Cdvd
    {
        private void InitializeRtcClock(DateTime time)
        {
            rtcBaseTime = time;
            rtcCrystalNumeratorRemainder = 0;
            rtcCrystalTickRemainder = 0;
            rtcClockValid = true;
        }

        public void Advance(uint eeCycles)
        {
            if (eeCycles == 0)
                return;

            ulong totalCrystalNumerator =
                rtcCrystalNumeratorRemainder + ((ulong)eeCycles * RtcCrystalTicksPerSecond);
            ulong completedCrystalTicks = totalCrystalNumerator / RtcInputClockHz;
            rtcCrystalNumeratorRemainder = totalCrystalNumerator % RtcInputClockHz;

            if (completedCrystalTicks == 0)
                return;

            ulong totalCrystalTicks = rtcCrystalTickRemainder + completedCrystalTicks;
            ulong completedSeconds = totalCrystalTicks / RtcCrystalTicksPerSecond;
            rtcCrystalTickRemainder = (uint)(totalCrystalTicks % RtcCrystalTicksPerSecond);

            if (completedSeconds != 0)
                AdvanceRtcSeconds(completedSeconds);
        }

        public void AdvanceRtcCrystalTicks(uint crystalTicks)
        {
            if (crystalTicks == 0)
                return;

            ulong totalCrystalTicks = rtcCrystalTickRemainder + (ulong)crystalTicks;
            ulong completedSeconds = totalCrystalTicks / RtcCrystalTicksPerSecond;
            rtcCrystalTickRemainder = (uint)(totalCrystalTicks % RtcCrystalTicksPerSecond);

            if (completedSeconds != 0)
                AdvanceRtcSeconds(completedSeconds);
        }

        private void AdvanceRtcSeconds(ulong seconds)
        {
            if (seconds == 0)
                return;

            ulong maxSeconds = (ulong)Math.Max(0, (DateTime.MaxValue.Ticks - rtcBaseTime.Ticks) / TimeSpan.TicksPerSecond);
            ulong clampedSeconds = Math.Min(seconds, maxSeconds);
            rtcBaseTime = rtcBaseTime.AddTicks((long)clampedSeconds * TimeSpan.TicksPerSecond);

        }


        private static byte ToBcd(int value)
        {
            value %= 100;
            if (value < 0)
                value = 0;
            return (byte)(((value / 10) << 4) | (value % 10));
        }

        private static int FromBcd(byte value)
        {
            return ((value >> 4) * 10) + (value & 0x0F);
        }

        private DateTime GetRtcTime()
        {
            if (!rtcClockValid)
            {
                return rtcBaseTime;
            }

            return rtcBaseTime;
        }

        private static void WriteMsf(byte[] data, int offset, uint lsn)
        {
            uint minute = lsn / (60u * 75u);
            uint second = (lsn / 75u) % 60u;
            uint frame = lsn % 75u;

            data[offset + 0] = ToBcd((int)minute);
            data[offset + 1] = ToBcd((int)second);
            data[offset + 2] = ToBcd((int)frame);
        }

    }
}
