namespace PX86.GBCEmulator.HWController
{
    public sealed partial class APU
    {
        private static readonly byte[] ReadMasks =
        [
            0x80, 0x3F, 0, 0xFF, 0xBF, 0xFF, 0x3F, 0, 0xFF, 0xBF,
            0x7F, 0xFF, 0x9F, 0xFF, 0xBF, 0xFF, 0xFF, 0, 0, 0xBF,
            0, 0, 0x70
        ];

        public byte Read(int offset)
        {
            if (offset is 0x76 or 0x77)
            {
                int output = 0;
                int first = (offset - 0x76) * 2;
                for (int index = first; index < first + 2; index++)
                {
                    Channel channel = channels[index];
                    if (!channel.Enabled || !channel.DAC) continue;
                    int sample;
                    if (index < 2)
                    {
                        int duty = bus.Registers[index == 0 ? 0x11 : 0x16] >> 6;
                        int pattern = duty switch { 0 => 0x80, 1 => 0x81, 2 => 0xE1, _ => 0x7E };
                        sample = ((pattern >> channel.Position) & 1) != 0 ? channel.Volume : 0;
                    }
                    else if (index == 2)
                    {
                        int packed = bus.Registers[0x30 + channel.Position / 2];
                        int level = (bus.Registers[0x1C] >> 5) & 3;
                        sample = (channel.Position & 1) == 0 ? packed >> 4 : packed & 15;
                        sample = level == 0 ? 0 : sample >> (level - 1);
                    }
                    else
                        sample = (noise & 1) == 0 ? channel.Volume : 0;
                    output |= sample << ((index - first) * 4);
                }
                return (byte)output;
            }
            if (offset >= 0x30)
            {
                if (!bus.ColorHardware && channels[2].Enabled)
                    return bus.Registers[0x30 + channels[2].Position / 2];
                return bus.Registers[offset];
            }
            if (offset > 0x26) return 0xFF;
            if (offset != 0x26) return (byte)(bus.Registers[offset] | ReadMasks[offset - 0x10]);
            int status = bus.Registers[0x26] | 0x70;
            for (int i = 0; i < 4; i++) if (channels[i].Enabled) status |= 1 << i;
            return (byte)status;
        }

        public void Write(int offset, byte value)
        {
            if (offset >= 0x30)
            {
                int address = !bus.ColorHardware && channels[2].Enabled ? 0x30 + channels[2].Position / 2 : offset;
                bus.Registers[address] = value;
                return;
            }
            if (offset == 0x26)
            {
                bool powered = (bus.Registers[0x26] & 128) != 0;
                if ((value & 128) == 0)
                {
                    Array.Clear(bus.Registers, 0x10, 0x17);
                    foreach (Channel channel in channels)
                    {
                        channel.Enabled = channel.DAC = channel.LengthEnabled = false;
                        if (bus.ColorHardware) channel.Length = 0;
                    }
                }
                else if (!powered) sequencer = 0;
                bus.Registers[0x26] = (byte)(value & 128);
                return;
            }
            bool lengthRegister = offset is 0x11 or 0x16 or 0x1B or 0x20;
            if ((bus.Registers[0x26] & 128) == 0 && (bus.ColorHardware || !lengthRegister)) return;
            if (offset > 0x25) return;
            byte old = bus.Registers[offset];
            bus.Registers[offset] = value;
            if (offset == 0x10 && (old & 8) != 0 && (value & 8) == 0 && sweepNegated)
                channels[0].Enabled = false;
            if (lengthRegister)
            {
                int channel = offset == 0x11 ? 0 : offset == 0x16 ? 1 : offset == 0x1B ? 2 : 3;
                channels[channel].Length = channel == 2 ? 256 - value : 64 - (value & 63);
            }
            if (offset is 0x12 or 0x17 or 0x1A or 0x21)
            {
                int channel = offset == 0x12 ? 0 : offset == 0x17 ? 1 : offset == 0x1A ? 2 : 3;
                channels[channel].DAC = channel == 2 ? (value & 128) != 0 : (value & 0xF8) != 0;
                if (!channels[channel].DAC) channels[channel].Enabled = false;
            }
            if (offset is not (0x14 or 0x19 or 0x1E or 0x23)) return;
            int index = offset == 0x14 ? 0 : offset == 0x19 ? 1 : offset == 0x1E ? 2 : 3;
            Channel current = channels[index];
            bool extraLength = (sequencer & 1) != 0;
            if (!current.LengthEnabled && (value & 64) != 0 && extraLength && current.Length > 0)
                if (--current.Length == 0) current.Enabled = false;
            current.LengthEnabled = (value & 64) != 0;
            if ((value & 128) == 0) return;
            current.Enabled = current.DAC;
            if (current.Length == 0)
                current.Length = (index == 2 ? 256 : 64) - (current.LengthEnabled && extraLength ? 1 : 0);
            current.Position = 0;
            int envelope = bus.Registers[index == 0 ? 0x12 : index == 1 ? 0x17 : 0x21];
            current.Volume = envelope >> 4;
            current.EnvelopeTimer = (envelope & 7) == 0 ? 8 : envelope & 7;
            if (index < 3)
            {
                int low = index == 0 ? 0x13 : index == 1 ? 0x18 : 0x1D;
                current.Timer = (2048 - (bus.Registers[low] | (value & 7) << 8)) * (index == 2 ? 2 : 4);
            }
            else
            {
                noise = 0x7FFF;
                int polynomial = bus.Registers[0x22];
                current.Timer = ((polynomial & 7) == 0 ? 8 : (polynomial & 7) * 16) << (polynomial >> 4);
            }
            if (index != 0) return;
            sweepShadow = bus.Registers[0x13] | (value & 7) << 8;
            sweepTimer = (bus.Registers[0x10] >> 4) & 7;
            sweepEnabled = sweepTimer != 0 || (bus.Registers[0x10] & 7) != 0;
            if (sweepTimer == 0) sweepTimer = 8;
            sweepNegated = false;
            if ((bus.Registers[0x10] & 7) != 0) SweepFrequency();
        }
    }
}
