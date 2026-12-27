using System.Numerics;
using PX86.GBAEmulator.Memory;

namespace PX86.GBAEmulator.HWController
{
    public sealed partial class Timers
    {
        private readonly Bus bus;
        private readonly ushort[] reload = new ushort[4];
        private readonly int[] phase = new int[4];
        private uint activeMask;
        private static readonly int[] Divisors = { 1, 64, 256, 1024 };

        public readonly ushort[] Counter = new ushort[4];

        public Timers(Bus memory)
        {
            bus = memory;
        }

        public void Reset()
        {
            Array.Clear(Counter);
            Array.Clear(reload);
            Array.Clear(phase);
            activeMask = 0;
        }

        public void Write(int offset, byte value, byte previous)
        {
            int channel = (offset - 0x100) / 4;
            if ((offset & 3) < 2)
                reload[channel] = bus.ReadRegister16(0x100 + channel * 4);

            if ((offset & 3) == 2)
            {
                // Count-up timers advance from the preceding timer's overflow,
                // not once per CPU cycle.
                if ((value & 128) != 0 && (channel == 0 || (value & 4) == 0))
                    activeMask |= 1u << channel;
                else
                    activeMask &= ~(1u << channel);

                if ((value & 128) != 0 && (previous & 128) == 0)
                {
                    Counter[channel] = reload[channel];
                    phase[channel] = 0;
                }
            }
        }

        // Audio FIFO sampling is driven by timer overflows. Keep their event
        // boundaries visible to the APU and DMA instead of advancing a whole
        // PPU segment before mixing the intervening audio samples.
        public int CyclesToSoundEvent()
        {
            if ((bus.Registers[0x84] & 0x80) == 0)
                return int.MaxValue;

            int soundControl = bus.ReadRegister16(0x82);
            int next = int.MaxValue;
            for (int fifo = 0; fifo < 2; fifo++)
            {
                int channel = (soundControl >> (10 + fifo * 4)) & 1;
                int control = bus.Registers[0x102 + channel * 4];
                if ((control & 0x80) == 0)
                    continue;

                // Timer 1 in count-up mode advances on Timer 0 overflow.
                if (channel == 1 && (control & 4) != 0)
                {
                    channel = 0;
                    control = bus.Registers[0x102];
                    if ((control & 0x80) == 0)
                        continue;
                }

                int divisor = Divisors[control & 3];
                int remaining = (0x10000 - Counter[channel]) * divisor - phase[channel];
                if (remaining < next)
                    next = remaining;
            }

            return next;
        }

        public int CyclesToOverflow()
        {
            int next = int.MaxValue;
            for (uint pending = activeMask; pending != 0; pending &= pending - 1)
            {
                int channel = BitOperations.TrailingZeroCount(pending);
                int divisor = Divisors[bus.Registers[0x102 + channel * 4] & 3];
                next = Math.Min(next, (0x10000 - Counter[channel]) * divisor - phase[channel]);
            }

            return next;
        }

        public void Advance(int cycles)
        {
            uint pending = activeMask;
            while (pending != 0)
            {
                int channel = BitOperations.TrailingZeroCount(pending);
                pending &= pending - 1;

                int control = bus.Registers[0x102 + channel * 4];
                int divisor = Divisors[control & 3];
                phase[channel] += cycles;
                int ticks = phase[channel] / divisor;
                phase[channel] %= divisor;
                if (ticks != 0)
                    Tick(channel, ticks);
            }
        }

        private void Tick(int channel, int ticks)
        {
            while (ticks > 0)
            {
                int remaining = 0x10000 - Counter[channel];
                if (ticks < remaining)
                {
                    Counter[channel] += (ushort)ticks;
                    break;
                }

                ticks -= remaining;
                Counter[channel] = reload[channel];
                int control = bus.Registers[0x102 + channel * 4];
                if ((control & 64) != 0)
                    bus.cpuio.Request(3 + channel);

                if (channel < 2)
                    bus.apu.TimerOverflow(channel);

                if (channel < 3 && (bus.Registers[0x106 + channel * 4] & 0x84) == 0x84)
                    Tick(channel + 1, 1);
            }
        }
    }
}
