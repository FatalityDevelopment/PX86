namespace PX86.NDSEmulator.HWController
{
    public sealed partial class Timers
    {
        public void Advance(int cycles)
        {
            int overflow = 0;
            for (int channel = 0; channel < 4; channel++)
            {
                ushort control = Control[channel];
                if ((control & 0x80) == 0)
                {
                    overflow = 0;
                    continue;
                }
                int ticks;
                if ((control & 4) != 0) ticks = overflow;
                else
                {
                    int shift = Shift[control & 3];
                    int elapsed = phase[channel] + cycles;
                    ticks = elapsed >> shift;
                    phase[channel] = elapsed & ((1 << shift) - 1);
                }
                overflow = 0;
                int total = Counter[channel] + ticks;
                if (total >= 0x10000)
                {
                    int period = 0x10000 - reload[channel];
                    int remaining = total - 0x10000;
                    overflow = 1 + remaining / period;
                    total = reload[channel] + remaining % period;
                    if ((control & 0x40) != 0) cpuio.Request(3 + channel);
                }
                Counter[channel] = (ushort)total;
            }
        }
    }
}
