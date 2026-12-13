using System;

namespace PX86.NDSEmulator.HWController
{
    public sealed partial class RTC
    {
        private ushort port;
        private int bit, length, register;
        private byte command;
        private bool reading, valid;
        private byte output;
        private readonly byte[] transfer = new byte[7];
        private readonly byte[] alarm1 = new byte[3];
        private readonly byte[] alarm2 = new byte[3];
        private byte status1 = 2, status2, adjustment, free;
        private TimeSpan offset;
        private int weekdayOffset;

        public ushort Read() => (ushort)((port & ~1) | ((port & 0x10) != 0 ? port & 1 : output));

        // Reset the serial interface, not the battery-backed clock.
        public void Reset()
        {
            port = 0;
            bit = length = register = 0;
            command = output = 0;
            reading = valid = false;
            Array.Clear(transfer);
        }
    }
}
