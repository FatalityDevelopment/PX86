namespace PX86.SEGAGenesisEmulator.HWController
{
    public sealed partial class YM2612
    {
        private static double[] CreateSineTable()
        {
            double[] values = new double[1024];
            for (int i = 0; i < values.Length; i++)
                values[i] = Math.Sin((i + 0.5) * (Math.PI * 2 / values.Length));
            return values;
        }

        private static double[] CreateAttenuationTable()
        {
            double[] values = new double[1024];
            for (int i = 0; i < values.Length; i++)
                values[i] = Math.Pow(2, -i / 64.0);
            return values;
        }

        private static double[,] CreateLFOPitchFactors()
        {
            double[] depth = [0, 3.4, 6.7, 10, 14, 20, 40, 80];
            double[,] values = new double[8, 32];
            for (int i = 0; i < 8; i++)
            {
                for (int j = 0; j < 32; j++)
                {
                    int pitch = j < 8 ? j : j < 24 ? 16 - j : j - 32;
                    values[i, j] = Math.Pow(2, depth[i] * pitch / (8.0 * 1200));
                }
            }
            return values;
        }

        public void Reset()
        {
            Array.Clear(registers);
            registers[0xB4] = 0xC0;
            registers[0xB5] = 0xC0;
            registers[0xB6] = 0xC0;
            registers[0x1B4] = 0xC0;
            registers[0x1B5] = 0xC0;
            registers[0x1B6] = 0xC0;
            Array.Clear(addresses);
            Array.Clear(phase);
            Array.Clear(keyed);
            Array.Clear(envelopeState);
            Array.Fill(envelope, 1023);
            Array.Clear(feedback);
            timerA = timerB = timerACycles = timerBCycles = clockRemainder = busyCycles = 0;
            envelopeClock = 0;
            ssgInverted = 0;
            frequencyHigh = specialFrequencyHigh = 0;
            lfoClock = lfoPhase = 0;
            status = 0;
            dac = 0x80;
            dacEnabled = false;
            Left = Right = 0;
        }

        public byte ReadStatus() => (byte)(status | (busyCycles > 0 ? 0x80 : 0));

        public void Write(int port, byte value)
        {
            int bank = port >> 1;
            switch (port & 1)
            {
                case 0:
                    addresses[bank] = value;
                    return;
                case 1:
                    break;
            }
            int address = addresses[bank];
            int index = bank * 256 + address;
            byte previous = registers[index];
            busyCycles = 32 * 6 * 7;
            switch (address)
            {
                case 0xA4:
                case 0xA5:
                case 0xA6:
                    frequencyHigh = (byte)(value & 0x3F);
                    return;
                case 0xA0:
                case 0xA1:
                case 0xA2:
                    registers[index + 4] = frequencyHigh;
                    break;
                case 0xAC:
                case 0xAD:
                case 0xAE:
                    if (bank == 0)
                        specialFrequencyHigh = (byte)(value & 0x3F);
                    return;
                case 0xA8:
                case 0xA9:
                case 0xAA:
                    if (bank == 0)
                        registers[index + 4] = specialFrequencyHigh;
                    break;
            }
            registers[index] = value;
            if (bank != 0)
                return;
            switch (address)
            {
                case 0x22:
                    if ((value & 8) == 0)
                        lfoClock = lfoPhase = 0;
                    break;
                case 0x24:
                case 0x25:
                    timerA = (registers[0x24] << 2) | (registers[0x25] & 3);
                    break;
                case 0x26:
                    timerB = value;
                    break;
                case 0x27:
                    if ((value & 0x10) != 0) status &= 0xFE;
                    if ((value & 0x20) != 0) status &= 0xFD;
                    if ((value & 1) != 0 && (previous & 1) == 0) timerACycles = 0;
                    if ((value & 2) != 0 && (previous & 2) == 0) timerBCycles = 0;
                    break;
                case 0x28:
                    int channel = value & 3;
                    if (channel == 3) break;
                    if ((value & 4) != 0) channel += 3;
                    for (int slot = 0; slot < 4; slot++)
                    {
                        int op = channel * 4 + slot;
                        bool on = (value & (0x10 << slot)) != 0;
                        if (on && !keyed[op])
                        {
                            ssgInverted &= ~(1u << op);
                            phase[op] = 0;
                            envelopeState[op] = 1;
                            int offset = channel / 3 * 256 + channel % 3 + SlotOffsets[slot];
                            if ((registers[0x50 + offset] & 31) == 31)
                            {
                                envelope[op] = 0;
                                envelopeState[op] = 2;
                            }
                        }
                        else if (!on && keyed[op])
                        {
                            int offset = channel / 3 * 256 + channel % 3 + SlotOffsets[slot];
                            int shape = registers[0x90 + offset];
                            if ((shape & 8) != 0)
                            {
                                if (((shape & 4) != 0) ^ ((ssgInverted & (1u << op)) != 0))
                                    envelope[op] = (512 - (int)envelope[op]) & 1023;
                                if (envelope[op] >= 512)
                                    envelope[op] = 1023;
                            }
                            envelopeState[op] = 4;
                        }
                        keyed[op] = on;
                    }
                    break;
                case 0x2A:
                    dac = value;
                    break;
                case 0x2B:
                    dacEnabled = (value & 0x80) != 0;
                    break;
            }
        }

        public void Advance(int masterCycles)
        {
            busyCycles = Math.Max(0, busyCycles - masterCycles);
            byte control = registers[0x27];
            if ((control & 1) != 0)
            {
                timerACycles += masterCycles;
                int period = (1024 - timerA) * 144 * 7;
                while (timerACycles >= period)
                {
                    timerACycles -= period;
                    if ((control & 4) != 0) status |= 1;
                }
            }
            if ((control & 2) != 0)
            {
                timerBCycles += masterCycles;
                int period = (256 - timerB) * 2304 * 7;
                while (timerBCycles >= period)
                {
                    timerBCycles -= period;
                    if ((control & 8) != 0) status |= 2;
                }
            }
            clockRemainder += masterCycles;
            while (clockRemainder >= 1008)
            {
                clockRemainder -= 1008;
                RenderSample();
            }
        }
    }
}
