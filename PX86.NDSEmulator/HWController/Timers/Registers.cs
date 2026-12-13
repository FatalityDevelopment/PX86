namespace PX86.NDSEmulator.HWController
{
    public sealed partial class Timers
    {
        private readonly CPUIO cpuio;
        public readonly ushort[] Counter = new ushort[4];
        public readonly ushort[] Control = new ushort[4];
        private readonly ushort[] reload = new ushort[4];
        private readonly int[] phase = new int[4];
        private static readonly int[] Shift = [0, 6, 8, 10];

        public Timers(CPUIO cpuio)
        {
            this.cpuio = cpuio;
        }

        public void Reset()
        {
            Array.Clear(Counter);
            Array.Clear(Control);
            Array.Clear(reload);
            Array.Clear(phase);
        }

        public void Write(int channel, uint value, uint mask)
        {
            reload[channel] = (ushort)((reload[channel] & ~mask) | (value & mask));
            ushort old = Control[channel];
            uint highMask = mask >> 16;
            Control[channel] = (ushort)((old & ~highMask) | ((value >> 16) & highMask & (channel == 0 ? 0xC3u : 0xC7u)));
            if ((old & 0x80) == 0 && (Control[channel] & 0x80) != 0)
            {
                Counter[channel] = reload[channel];
                phase[channel] = 0;
            }
        }
    }
}
