namespace PX86.SEGAGenesisEmulator.HWController
{
    public sealed partial class YM2612
    {
        // Register-driven four-operator FM, with the YM2612's eight connection algorithms.
        // Envelope and phase calculations are numerical approximations of the chip's discrete tables.
        private static int Modulation(double sample) => ((int)(sample * 8192)) >> 1;

        private double Operator(int channel, int slot, int modulation, int fnum, int block)
        {
            int offset = channel / 3 * 256 + channel % 3 + SlotOffsets[slot];
            int op = channel * 4 + slot;
            if (channel == 2 && (registers[0x27] & 0xC0) != 0)
            {
                int frequencyRegister = slot switch
                {
                    0 => 0xA9,
                    1 => 0xAA,
                    2 => 0xA8,
                    _ => 0xA2
                };
                fnum = registers[frequencyRegister] | ((registers[frequencyRegister + 4] & 7) << 8);
                block = (registers[frequencyRegister + 4] >> 3) & 7;
            }
            int channelOffset = channel / 3 * 256 + channel % 3;
            if ((registers[0x22] & 8) != 0)
            {
                int sensitivity = registers[0xB4 + channelOffset] & 7;
                if (sensitivity != 0)
                {
                    fnum = Math.Clamp((int)Math.Round(fnum * LFOPitchFactors[sensitivity, lfoPhase >> 2]), 0, 2047);
                }
            }
            int shape = registers[0x90 + offset] & 15;
            bool ssg = (shape & 8) != 0;
            uint operatorBit = 1u << op;
            // SSG-EG changes direction or restarts at the half-range boundary.
            if (ssg && envelopeState[op] != 0 && envelopeState[op] != 4 && envelope[op] >= 512)
            {
                if ((shape & 1) != 0)
                {
                    if ((shape & 2) != 0)
                        ssgInverted |= operatorBit;
                    if (envelopeState[op] != 1)
                    {
                        bool inverted = ((shape & 4) != 0) ^ ((ssgInverted & operatorBit) != 0);
                        envelope[op] = inverted ? 512 : 1023;
                    }
                }
                else
                {
                    if ((shape & 2) != 0)
                        ssgInverted ^= operatorBit;
                    else
                        phase[op] = 0;
                    if (envelopeState[op] != 1)
                        envelopeState[op] = 1;
                }
            }
            int multiple = registers[0x30 + offset] & 15;
            int detune = (registers[0x30 + offset] >> 4) & 7;
            int keyCode = block * 4 + (fnum < 0x380 ? 0 : fnum < 0x400 ? 1 : fnum < 0x480 ? 2 : 3);
            int fine = detune & 3;
            if (fine != 0)
                fine = (fine * (keyCode + 1)) >> 2;
            if ((detune & 4) != 0) fine = -fine;
            long increment = ((long)fnum << block) + fine;
            increment *= multiple == 0 ? 1 : multiple * 2;
            phase[op] += unchecked((uint)(increment << 10));

            int keyScale = registers[0x50 + offset] >> 6;
            int rateScale = keyCode >> (3 - keyScale);
            int attack = registers[0x50 + offset] & 31;
            int decay = registers[0x60 + offset] & 31;
            int sustainRate = registers[0x70 + offset] & 31;
            int release = (registers[0x80 + offset] & 15) * 4 + 2;
            int sustain = (registers[0x80 + offset] >> 4) * 32;
            if (sustain == 480)
                sustain = 992;

            if (envelopeState[op] == 2 && envelope[op] >= sustain)
                envelopeState[op] = 3;

            int rate = envelopeState[op] switch
            {
                1 => attack * 2,
                2 => decay * 2,
                3 => sustainRate * 2,
                4 => release,
                _ => 0
            };
            if (rate != 0)
            {
                int effective = Math.Min(63, rate + rateScale);
                if (envelopeState[op] == 1 && effective >= 62)
                {
                    envelope[op] = 0;
                    envelopeState[op] = 2;
                }
                else if (envelopeClock % 3 == 0)
                {
                    // The envelope generator advances once per three FM samples.
                    // Slow rates gate updates with the envelope counter; fast
                    // rates change the increment rather than the counter clock.
                    int counter = envelopeClock / 3;
                    int shift = Math.Max(0, 11 - (effective >> 2));
                    if ((counter & ((1 << shift) - 1)) == 0)
                    {
                        int cycle = (counter >> shift) & 7;
                        int step;
                        if (effective < 48)
                        {
                            int mask = (effective & 3) switch
                            {
                                0 => 0xAA,
                                1 => 0xBA,
                                2 => 0xEE,
                                _ => 0xFE
                            };
                            step = (mask >> cycle) & 1;
                        }
                        else if (effective < 60)
                        {
                            int mask = (effective & 3) switch
                            {
                                0 => 0x00,
                                1 => 0x88,
                                2 => 0xAA,
                                _ => 0xEE
                            };
                            step = (1 + ((mask >> cycle) & 1)) << ((effective - 48) >> 2);
                        }
                        else
                        {
                            step = 8;
                        }

                        int level = (int)envelope[op];
                        if (envelopeState[op] == 1)
                        {
                            level += (~level * step) >> 4;
                            if (level <= 0)
                            {
                                level = 0;
                                envelopeState[op] = 2;
                            }
                        }
                        else
                        {
                            if (!ssg)
                                level = Math.Min(1023, level + step);
                            else if (level < 512)
                                level = Math.Min(1023, level + step * 4);
                            if (ssg && envelopeState[op] == 4 && level >= 512)
                                level = 1023;
                            if (envelopeState[op] == 2 && level >= sustain)
                                envelopeState[op] = 3;
                            if (level == 1023 && envelopeState[op] == 4)
                                envelopeState[op] = 0;
                        }
                        envelope[op] = level;
                    }
                }
            }
            if (envelopeState[op] == 0)
                return 0;
            int levelOut = (int)envelope[op];
            if (ssg && envelopeState[op] != 4 &&
                (((shape & 4) != 0) ^ ((ssgInverted & operatorBit) != 0)))
                levelOut = (512 - levelOut) & 1023;
            int attenuation = levelOut + (registers[0x40 + offset] & 127) * 8;
            if ((registers[0x22] & 8) != 0 && (registers[0x60 + offset] & 0x80) != 0)
            {
                int amplitude = (lfoPhase < 64 ? 63 - lfoPhase : lfoPhase - 64) * 2;
                attenuation += amplitude >> LFOAmplitudeShifts[(registers[0xB4 + channelOffset] >> 4) & 3];
            }
            attenuation = Math.Min(1023, attenuation);
            // The signed 14-bit operator output feeds the 10-bit phase adder.
            int angle = ((int)(phase[op] >> 22) + modulation) & 1023;
            int output = Math.Clamp((int)(SineTable[angle] * AttenuationTable[attenuation] * 8192), -8192, 8191);
            return output / 8192.0;
        }

        private void RenderSample()
        {
            if (++envelopeClock == 49152)
                envelopeClock = 0;
            if ((registers[0x22] & 8) != 0 && ++lfoClock >= LFOClocks[registers[0x22] & 7])
            {
                lfoClock = 0;
                lfoPhase = (lfoPhase + 1) & 127;
            }

            double left = 0;
            double right = 0;
            for (int channel = 0; channel < 6; channel++)
            {
                int offset = channel / 3 * 256 + channel % 3;
                int frequency = registers[0xA0 + offset] | ((registers[0xA4 + offset] & 7) << 8);
                int block = (registers[0xA4 + offset] >> 3) & 7;
                int algorithm = registers[0xB0 + offset] & 7;
                int fb = (registers[0xB0 + offset] >> 3) & 7;
                int feedbackPhase = fb == 0 ? 0 :
                    ((int)((feedback[channel * 2] + feedback[channel * 2 + 1]) * 8192)) >> (10 - fb);
                double a = Operator(channel, 0, feedbackPhase, frequency, block);
                feedback[channel * 2 + 1] = feedback[channel * 2];
                feedback[channel * 2] = a;
                double b, c, sample;
                switch (algorithm)
                {
                    case 0:
                        b = Operator(channel, 1, Modulation(a), frequency, block);
                        c = Operator(channel, 2, Modulation(b), frequency, block);
                        sample = Operator(channel, 3, Modulation(c), frequency, block);
                        break;
                    case 1:
                        b = Operator(channel, 1, 0, frequency, block);
                        c = Operator(channel, 2, Modulation(a + b), frequency, block);
                        sample = Operator(channel, 3, Modulation(c), frequency, block);
                        break;
                    case 2:
                        b = Operator(channel, 1, 0, frequency, block);
                        c = Operator(channel, 2, Modulation(b), frequency, block);
                        sample = Operator(channel, 3, Modulation(a + c), frequency, block);
                        break;
                    case 3:
                        b = Operator(channel, 1, Modulation(a), frequency, block);
                        c = Operator(channel, 2, 0, frequency, block);
                        sample = Operator(channel, 3, Modulation(b + c), frequency, block);
                        break;
                    case 4:
                        b = Operator(channel, 1, Modulation(a), frequency, block);
                        c = Operator(channel, 2, 0, frequency, block);
                        sample = b + Operator(channel, 3, Modulation(c), frequency, block);
                        break;
                    case 5:
                        b = Operator(channel, 1, Modulation(a), frequency, block);
                        c = Operator(channel, 2, Modulation(a), frequency, block);
                        sample = b + c + Operator(channel, 3, Modulation(a), frequency, block);
                        break;
                    case 6:
                        b = Operator(channel, 1, Modulation(a), frequency, block);
                        c = Operator(channel, 2, 0, frequency, block);
                        sample = b + c + Operator(channel, 3, 0, frequency, block);
                        break;
                    default:
                        b = Operator(channel, 1, 0, frequency, block);
                        c = Operator(channel, 2, 0, frequency, block);
                        sample = a + b + c + Operator(channel, 3, 0, frequency, block);
                        break;
                }
                if (channel == 5 && dacEnabled)
                    sample = (dac - 128) / 128.0;

                // Multiple carriers share one signed channel accumulator.
                sample = Math.Clamp(sample, -1.0, 8191.0 / 8192.0);
                if ((registers[0xB4 + offset] & 0x80) != 0)
                    left += sample;
                if ((registers[0xB4 + offset] & 0x40) != 0)
                    right += sample;
            }
            Left = (int)(left * ChannelAmplitude);
            Right = (int)(right * ChannelAmplitude);
        }
    }
}
