using PX86.GBAEmulator.Memory;

namespace PX86.GBAEmulator.HWController
{
    public sealed partial class APU
    {
        private readonly Bus bus;
        private readonly Queue<sbyte>[] fifo = { new(32), new(32) };
        private readonly sbyte[] direct = new sbyte[2];
        private readonly byte[] waveRAM = new byte[32];
        private readonly int[] phase = new int[4];
        private readonly int[] timer = new int[4];
        private readonly int[] length = new int[4];
        private readonly int[] volume = new int[4];
        private readonly int[] envelope = new int[4];
        private readonly bool[] enabled = new bool[4];
        private static readonly byte[] Duties = { 0x01, 0x81, 0x87, 0x7e };

        private int sampleClock;
        private int oscillatorCycles;
        private int sequencerClock;
        private int sequencerStep;
        private int sweepClock;
        private int sweepFrequency;
        private bool sweepEnabled, sweepNegated;
        private uint noise = 0x7fff;

        public int Volume = 100;
        public Action<short, short>? Output;

        public APU(Bus memory)
        {
            bus = memory;
        }

        public void Reset()
        {
            foreach (Queue<sbyte> queue in fifo)
                queue.Clear();

            Array.Clear(direct);
            Array.Clear(waveRAM);
            Array.Clear(phase);
            Array.Clear(timer);
            Array.Clear(length);
            Array.Clear(volume);
            Array.Clear(envelope);
            Array.Clear(enabled);
            sampleClock = 0;
            oscillatorCycles = 0;
            sequencerClock = 0;
            sequencerStep = 0;
            sweepClock = 0;
            sweepFrequency = 0;
            sweepEnabled = sweepNegated = false;
            noise = 0x7fff;
            bus.Registers[0x88] = 0;
            bus.Registers[0x89] = 2;
        }

        public byte ReadWave(int offset)
        {
            int playingBank = (bus.Registers[0x70] >> 6) & 1;
            return waveRAM[((playingBank ^ 1) << 4) | (offset & 15)];
        }

        public void Write(int offset, byte value)
        {
            if (offset == 0x60 && sweepNegated && (value & 8) == 0)
                enabled[0] = false;
            if (offset >= 0x90 && offset <= 0x9f)
            {
                int playingBank = (bus.Registers[0x70] >> 6) & 1;
                waveRAM[((playingBank ^ 1) << 4) | (offset & 15)] = value;
                return;
            }

            if (offset >= 0xa0)
            {
                int fifoChannel = (offset - 0xa0) / 4;
                if (fifo[fifoChannel].Count < 32)
                    fifo[fifoChannel].Enqueue((sbyte)value);
                return;
            }

            if (offset == 0x83)
            {
                if ((value & 8) != 0)
                {
                    fifo[0].Clear();
                    direct[0] = 0;
                }

                if ((value & 128) != 0)
                {
                    fifo[1].Clear();
                    direct[1] = 0;
                }

                bus.Registers[offset] &= 0x77;
            }

            if (offset == 0x84 && (value & 128) == 0)
                Array.Clear(enabled);

            int channel = offset switch
            {
                0x65 => 0,
                0x6d => 1,
                0x75 => 2,
                0x7d => 3,
                _ => -1
            };
            if (channel < 0 || (value & 128) == 0)
                return;

            enabled[channel] = true;
            phase[channel] = 0;
            timer[channel] = 0;
            int baseOffset = channel switch
            {
                0 => 0x62,
                1 => 0x68,
                2 => 0x72,
                _ => 0x78
            };

            length[channel] = channel == 2
                ? 256 - bus.Registers[baseOffset]
                : 64 - (bus.Registers[baseOffset] & 63);

            int env = bus.Registers[baseOffset + 1];
            volume[channel] = env >> 4;
            envelope[channel] = (env & 7) == 0 ? 8 : env & 7;
            if (channel != 2 && (env & 0xf8) == 0)
                enabled[channel] = false;
            if (channel == 2 && (bus.Registers[0x70] & 128) == 0)
                enabled[channel] = false;

            if (channel == 0)
            {
                sweepFrequency = bus.ReadRegister16(0x64) & 2047;
                sweepClock = (bus.Registers[0x60] >> 4) & 7;
                if (sweepClock == 0)
                    sweepClock = 8;
                int sweep = bus.Registers[0x60];
                int shift = sweep & 7;
                sweepEnabled = (sweep & 0x77) != 0;
                sweepNegated = false;
                if (shift != 0)
                {
                    int delta = sweepFrequency >> shift;
                    int target = sweepFrequency + ((sweep & 8) != 0 ? -delta : delta);
                    sweepNegated = (sweep & 8) != 0;
                    if (target > 2047) enabled[0] = false;
                }
            }

            if (channel == 3)
                noise = 0x7fff;
        }

        public void TimerOverflow(int timerIndex)
        {
            int control = bus.ReadRegister16(0x82);
            for (int channel = 0; channel < 2; channel++)
            {
                if (((control >> (10 + channel * 4)) & 1) != timerIndex)
                    continue;

                if (fifo[channel].Count != 0)
                    direct[channel] = fifo[channel].Dequeue();
                if (fifo[channel].Count <= 16)
                    bus.dmac.RequestFIFO(channel);
            }
        }

        public int CyclesToSample => 512 - sampleClock;

        public void Advance(int cycles)
        {
            while (cycles > 0)
            {
                int elapsed = Math.Min(cycles, 512 - sampleClock);
                cycles -= elapsed;
                sampleClock += elapsed;
                oscillatorCycles += elapsed;
                sequencerClock += elapsed;
                while (sequencerClock >= 32768)
                {
                    sequencerClock -= 32768;
                    for (int channel = 0; channel < 4; channel++)
                    {
                        int high = channel switch
                        {
                            0 => 0x65,
                            1 => 0x6d,
                            2 => 0x75,
                            _ => 0x7d
                        };

                        if ((sequencerStep & 1) == 0 && (bus.Registers[high] & 64) != 0 &&
                            length[channel] > 0 && --length[channel] == 0)
                            enabled[channel] = false;

                        if (channel != 2 && sequencerStep == 7 && --envelope[channel] <= 0)
                        {
                            int offset = channel == 0 ? 0x63 : channel == 1 ? 0x69 : 0x79;
                            int env = bus.Registers[offset];
                            envelope[channel] = (env & 7) == 0 ? 8 : env & 7;
                            if ((env & 7) != 0)
                            {
                                int change = (env & 8) != 0 ? 1 : -1;
                                volume[channel] = Math.Clamp(volume[channel] + change, 0, 15);
                            }
                        }
                    }

                    if (sequencerStep is 2 or 6 && --sweepClock <= 0)
                    {
                        int sweep = bus.Registers[0x60];
                        int shift = sweep & 7;
                        sweepClock = (sweep >> 4) & 7;
                        if (sweepClock == 0)
                            sweepClock = 8;

                        if (sweepEnabled && (sweep & 0x70) != 0 && enabled[0])
                        {
                            int delta = sweepFrequency >> shift;
                            int next = sweepFrequency + ((sweep & 8) != 0 ? -delta : delta);
                            if ((sweep & 8) != 0) sweepNegated = true;
                            if (next > 2047)
                            {
                                enabled[0] = false;
                            }
                            else if (shift != 0)
                            {
                                sweepFrequency = next;
                                bus.Registers[0x64] = (byte)next;
                                bus.Registers[0x65] = (byte)((bus.Registers[0x65] & 0xf8) | (next >> 8));
                                int secondDelta = next >> shift;
                                int secondTarget = next + ((sweep & 8) != 0 ? -secondDelta : secondDelta);
                                if (secondTarget > 2047) enabled[0] = false;
                            }
                        }
                    }

                    sequencerStep = (sequencerStep + 1) & 7;
                }

                if (sampleClock == 512)
                {
                    sampleClock = 0;
                    ClockOscillators();
                    Mix();
                }
            }
        }

        // Advances PSG oscillators only at a PCM sample boundary or before a
        // sound-register write. Per-instruction oscillator loops are unnecessary.
        public void ClockOscillators()
        {
            int cycles = oscillatorCycles;
            if (cycles == 0)
                return;

            oscillatorCycles = 0;
            for (int channel = 0; channel < 4; channel++)
            {
                int period;
                if (channel < 3)
                {
                    int offset = channel == 0 ? 0x64 : channel == 1 ? 0x6c : 0x74;
                    int frequency = bus.ReadRegister16(offset) & 2047;
                    period = (2048 - frequency) * (channel == 2 ? 8 : 16);
                }
                else
                {
                    int noiseRegister = bus.Registers[0x7c];
                    period = ((noiseRegister & 7) == 0 ? 32 : (noiseRegister & 7) * 64) << (noiseRegister >> 4);
                }

                timer[channel] += cycles;
                while (timer[channel] >= period)
                {
                    timer[channel] -= period;
                    phase[channel] = (phase[channel] + 1) & 63;
                    if (channel == 3)
                    {
                        uint bit = (noise ^ (noise >> 1)) & 1;
                        noise = (noise >> 1) | (bit << 14);
                        if ((bus.Registers[0x7c] & 8) != 0)
                            noise = (noise & ~64u) | (bit << 6);
                    }
                }
            }
        }

        private void Mix()
        {
            int left = 0;
            int right = 0;
            int status = 0;
            if ((bus.Registers[0x84] & 128) != 0)
            {
                int routing = bus.Registers[0x81];
                for (int channel = 0; channel < 4; channel++)
                {
                    if (!enabled[channel])
                        continue;

                    status |= 1 << channel;
                    int sample;
                    if (channel < 2)
                    {
                        int duty = bus.Registers[channel == 0 ? 0x62 : 0x68] >> 6;
                        sample = ((Duties[duty] >> (phase[channel] & 7)) & 1) != 0
                            ? volume[channel] : -volume[channel];
                    }
                    else if (channel == 2)
                    {
                        int waveControl = bus.Registers[0x70];
                        int playingBank = (waveControl >> 6) & 1;
                        int index = phase[channel] & ((waveControl & 0x20) != 0 ? 63 : 31);
                        int bank = (playingBank ^ (index >> 5)) & 1;
                        int packed = waveRAM[(bank << 4) | ((index & 31) >> 1)];
                        sample = ((index & 1) == 0 ? packed >> 4 : packed & 15) * 2 - 15;
                        int level = bus.Registers[0x73];
                        sample = (level & 128) != 0 ? sample * 3 / 4 : ((level >> 5) & 3) switch
                        {
                            0 => 0,
                            1 => sample,
                            2 => sample / 2,
                            _ => sample / 4
                        };
                    }
                    else
                    {
                        sample = (noise & 1) == 0 ? volume[channel] : -volume[channel];
                    }

                    if ((routing & (1 << channel)) != 0)
                        right += sample;
                    if ((routing & (16 << channel)) != 0)
                        left += sample;
                }

                int ratio = bus.Registers[0x82] & 3;
                int gain = 1 << Math.Min(ratio, 2);
                // A PSG channel spans one quarter of a full-volume FIFO.
                // Keep both sources in the hardware mixer's signed 10-bit units.
                left = left * (((bus.Registers[0x80] >> 4) & 7) + 1) * gain / 4;
                right = right * ((bus.Registers[0x80] & 7) + 1) * gain / 4;

                int control = bus.ReadRegister16(0x82);
                for (int channel = 0; channel < 2; channel++)
                {
                    int sample = direct[channel] * ((control & (4 << channel)) != 0 ? 4 : 2);
                    if ((control & (0x100 << (channel * 4))) != 0)
                        right += sample;
                    if ((control & (0x200 << (channel * 4))) != 0)
                        left += sample;
                }
            }

            bus.Registers[0x84] = (byte)((bus.Registers[0x84] & 128) | status);
            int biasControl = bus.ReadRegister16(0x88);
            int bias = biasControl & 0x3fe;
            int resolutionMask = ~((1 << (1 + (biasControl >> 14))) - 1);
            int leftDAC = Math.Clamp(left + bias, 0, 1023) & resolutionMask;
            int rightDAC = Math.Clamp(right + bias, 0, 1023) & resolutionMask;
            int leftOutput = (leftDAC - 512) * 64 * Volume / 100;
            int rightOutput = (rightDAC - 512) * 64 * Volume / 100;
            Output?.Invoke((short)leftOutput, (short)rightOutput);
        }
    }
}
