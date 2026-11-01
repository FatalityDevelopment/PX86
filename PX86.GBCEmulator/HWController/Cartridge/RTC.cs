namespace PX86.GBCEmulator.HWController
{
    public sealed partial class Cartridge
    {
        private readonly byte[] rtc = new byte[5];
        private readonly byte[] latchedRTC = new byte[5];
        private byte latchValue;
        private int rtcCycles;

        public void Tick()
        {
            if (!rtcPresent || (rtc[4] & 0x40) != 0 || ++rtcCycles < 4194304)
                return;
            rtcCycles = 0;
            AdvanceRTC(1);
        }

        private void AdvanceRTC(long seconds)
        {
            long days = rtc[3] | (rtc[4] & 1) << 8;
            long total = seconds + rtc[0] + rtc[1] * 60L + rtc[2] * 3600L + days * 86400L;
            rtc[0] = (byte)(total % 60);
            rtc[1] = (byte)(total / 60 % 60);
            rtc[2] = (byte)(total / 3600 % 24);
            days = total / 86400;
            rtc[3] = (byte)days;
            rtc[4] = (byte)((rtc[4] & 0xC0) | (int)((days >> 8) & 1) | (days >= 512 ? 0x80 : 0));
            Dirty = true;
        }

        private void LoadRTC(ReadOnlySpan<byte> bytes)
        {
            bytes[..5].CopyTo(rtc);
            long elapsed = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - BitConverter.ToInt64(bytes[5..]);
            if (elapsed > 0 && (rtc[4] & 0x40) == 0)
                AdvanceRTC(elapsed);
            Array.Copy(rtc, latchedRTC, 5);
        }

        private void SaveRTC(Span<byte> bytes)
        {
            rtc.AsSpan().CopyTo(bytes);
            BitConverter.TryWriteBytes(bytes[5..], DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        }
    }
}
