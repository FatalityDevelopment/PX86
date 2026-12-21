namespace PX86.SEGAGenesisEmulator.HWController
{
    public sealed partial class SN76489
    {
        public void Reset()
        {
            Array.Clear(tonePeriod);
            Array.Fill(volume, (byte)15);
            Array.Fill(counter, 1);
            Array.Clear(output);
            noise = 0;
            latch = 0;
            shiftRegister = 0x8000;
            clockRemainder = 0;
        }

        public void Write(byte value)
        {
            if ((value & 0x80) != 0)
                latch = (byte)((value >> 4) & 7);
            int channel = latch >> 1;
            if ((latch & 1) != 0)
            {
                volume[channel] = (byte)(value & 15);
                return;
            }
            if (channel == 3)
            {
                noise = (byte)(value & 7);
                shiftRegister = 0x8000;
                return;
            }
            if ((value & 0x80) != 0)
                tonePeriod[channel] = (ushort)((tonePeriod[channel] & 0x3F0) | (value & 15));
            else
                tonePeriod[channel] = (ushort)((tonePeriod[channel] & 15) | ((value & 0x3F) << 4));
        }

        public void Advance(int masterCycles)
        {
            // PSG input clock is master / 15; its divider advances at clock / 16.
            clockRemainder += masterCycles;
            while (clockRemainder >= 240)
            {
                clockRemainder -= 240;
                bool noiseClock = false;
                for (int channel = 0; channel < 3; channel++)
                {
                    if (--counter[channel] > 0)
                        continue;
                    counter[channel] = Math.Max(1, (int)tonePeriod[channel]);
                    output[channel] = !output[channel];
                    if (channel == 2 && output[channel])
                        noiseClock = true;
                }
                if ((noise & 3) != 3)
                {
                    noiseClock = false;
                    if (--counter[3] <= 0)
                    {
                        counter[3] = 0x10 << (noise & 3);
                        output[3] = !output[3];
                        noiseClock = output[3];
                    }
                }
                if (noiseClock)
                {
                    int feedback = (noise & 4) != 0 ? (shiftRegister ^ (shiftRegister >> 3)) & 1 : shiftRegister & 1;
                    shiftRegister = (ushort)((shiftRegister >> 1) | (feedback << 15));
                }
            }
        }

        public int Sample()
        {
            int sample = 0;
            for (int channel = 0; channel < 3; channel++)
            {
                int amplitude = Amplitude[volume[channel]];
                sample += output[channel] || tonePeriod[channel] <= 1 ? amplitude : -amplitude;
            }
            int noiseAmplitude = Amplitude[volume[3]];
            sample += (shiftRegister & 1) != 0 ? noiseAmplitude : -noiseAmplitude;
            return sample;
        }
    }
}
