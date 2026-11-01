using PX86.GBCEmulator.Memory;

namespace PX86.GBCEmulator.HWController
{
    public sealed partial class APU
    {
        private sealed class Channel
        {
            public bool Enabled, DAC, LengthEnabled;
            public int Length, Timer, Position, Volume, EnvelopeTimer;
        }

        private readonly Bus bus;
        private readonly Channel[] channels = [new(), new(), new(), new()];
        private int sampleClock, sequencer, sweepTimer, sweepShadow;
        private bool sweepEnabled, sweepNegated;
        private ushort noise = 0x7FFF;
        private double leftCapacitor, rightCapacitor;
        public int Volume = 100;
        public Action<short, short>? Output;

        public APU(Bus memory) { bus = memory; }

        public void Reset(bool useBIOS)
        {
            for (int i = 0; i < 4; i++) channels[i] = new Channel();
            Array.Clear(bus.Registers, 0x10, 0x30);
            sampleClock = sequencer = sweepTimer = sweepShadow = 0;
            sweepEnabled = sweepNegated = false;
            noise = 0x7FFF;
            leftCapacitor = rightCapacitor = 0;
            if (!useBIOS)
            {
                bus.Registers[0x26] = 0x80;
                bus.Registers[0x24] = 0x77;
                bus.Registers[0x25] = 0xF3;
                bus.Registers[0x11] = 0x80;
                bus.Registers[0x12] = 0xF3;
                channels[0].DAC = true;
            }
        }

        public void Tick()
        {
            if ((bus.Registers[0x26] & 0x80) != 0)
            {
                for (int index = 0; index < 2; index++)
                {
                    Channel channel = channels[index];
                    if (--channel.Timer > 0) continue;
                    int register = index == 0 ? 0x13 : 0x18;
                    int frequency = bus.Registers[register] | (bus.Registers[register + 1] & 7) << 8;
                    channel.Timer = (2048 - frequency) * 4;
                    channel.Position = (channel.Position + 1) & 7;
                }
                Channel wave = channels[2];
                if (--wave.Timer <= 0)
                {
                    wave.Timer = (2048 - (bus.Registers[0x1D] | (bus.Registers[0x1E] & 7) << 8)) * 2;
                    wave.Position = (wave.Position + 1) & 31;
                }
                Channel noiseChannel = channels[3];
                if (--noiseChannel.Timer <= 0)
                {
                    int polynomial = bus.Registers[0x22];
                    int divisor = (polynomial & 7) == 0 ? 8 : (polynomial & 7) * 16;
                    noiseChannel.Timer = divisor << (polynomial >> 4);
                    int feedback = (noise ^ (noise >> 1)) & 1;
                    noise = (ushort)((noise >> 1) | feedback << 14);
                    if ((polynomial & 8) != 0)
                        noise = (ushort)((noise & ~0x40) | feedback << 6);
                }
            }
            if (++sampleClock < 128) return;
            sampleClock = 0;
            int left = 0, right = 0;
            for (int index = 0; index < 4; index++)
            {
                Channel channel = channels[index];
                if (!channel.Enabled || !channel.DAC) continue;
                int value;
                if (index < 2)
                {
                    int duty = bus.Registers[index == 0 ? 0x11 : 0x16] >> 6;
                    int pattern = duty switch { 0 => 0x80, 1 => 0x81, 2 => 0xE1, _ => 0x7E };
                    value = ((pattern >> channel.Position) & 1) != 0 ? channel.Volume : 0;
                }
                else if (index == 2)
                {
                    int packed = bus.Registers[0x30 + channel.Position / 2];
                    value = (channel.Position & 1) == 0 ? packed >> 4 : packed & 15;
                    int level = (bus.Registers[0x1C] >> 5) & 3;
                    value = level == 0 ? 0 : value >> (level - 1);
                }
                else value = (noise & 1) == 0 ? channel.Volume : 0;
                value = value * 2 - 15;
                if ((bus.Registers[0x25] & (1 << index)) != 0) right += value;
                if ((bus.Registers[0x25] & (16 << index)) != 0) left += value;
            }
            double inputLeft = left * (((bus.Registers[0x24] >> 4) & 7) + 1) * 64;
            double inputRight = right * ((bus.Registers[0x24] & 7) + 1) * 64;
            double outputLeft = inputLeft - leftCapacitor;
            double outputRight = inputRight - rightCapacitor;
            leftCapacitor = inputLeft - outputLeft * 0.9946;
            rightCapacitor = inputRight - outputRight * 0.9946;
            Output?.Invoke(
                (short)Math.Clamp(outputLeft * Volume / 100, short.MinValue, short.MaxValue),
                (short)Math.Clamp(outputRight * Volume / 100, short.MinValue, short.MaxValue));
        }

        public void ClockSequencer()
        {
            if ((bus.Registers[0x26] & 128) == 0) return;
            if ((sequencer & 1) == 0)
                foreach (Channel channel in channels)
                    if (channel.LengthEnabled && channel.Length > 0 && --channel.Length == 0)
                        channel.Enabled = false;
            if (sequencer is 2 or 6 && --sweepTimer <= 0)
            {
                int period = (bus.Registers[0x10] >> 4) & 7;
                sweepTimer = period == 0 ? 8 : period;
                if (sweepEnabled && period != 0)
                {
                    int frequency = SweepFrequency();
                    if (frequency <= 2047 && (bus.Registers[0x10] & 7) != 0)
                    {
                        sweepShadow = frequency;
                        bus.Registers[0x13] = (byte)frequency;
                        bus.Registers[0x14] = (byte)((bus.Registers[0x14] & ~7) | frequency >> 8);
                        SweepFrequency();
                    }
                }
            }
            if (sequencer == 7)
            {
                for (int index = 0; index < 4; index++)
                {
                    if (index == 2) continue;
                    Channel channel = channels[index];
                    if (--channel.EnvelopeTimer > 0) continue;
                    int envelope = bus.Registers[index == 0 ? 0x12 : index == 1 ? 0x17 : 0x21];
                    int period = envelope & 7;
                    channel.EnvelopeTimer = period == 0 ? 8 : period;
                    if (period == 0) continue;
                    int next = channel.Volume + ((envelope & 8) != 0 ? 1 : -1);
                    if (next is >= 0 and <= 15) channel.Volume = next;
                }
            }
            sequencer = (sequencer + 1) & 7;
        }

        private int SweepFrequency()
        {
            int delta = sweepShadow >> (bus.Registers[0x10] & 7);
            bool subtract = (bus.Registers[0x10] & 8) != 0;
            int frequency = sweepShadow + (subtract ? -delta : delta);
            if (subtract) sweepNegated = true;
            if (frequency > 2047) channels[0].Enabled = false;
            return frequency;
        }
    }
}
