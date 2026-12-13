using PX86.PS1Emulator.Memory;

namespace PX86.PS1Emulator.HWController
{
    public sealed unsafe partial class SPU
    {
        private int reverbOffset, reverbPosition, reverbChannel;
        private readonly short[] reverbHistory = new short[512];
        private static readonly short[] ReverbCoefficients =
        {
            -1, 0, 2, 0, -10, 0, 35, 0, -103, 0, 266, 0, -616, 0,
            1332, 0, -2960, 0, 10246, 16384, 10246, 0, -2960, 0,
            1332, 0, -616, 0, 266, 0, -103, 0, 35, 0, -10, 0, 2, 0, -1
        };

        private void ProcessReverb(ushort* regs, ushort* ram, int left, int right, out int resultLeft, out int resultRight)
        {
            // All addresses below are halfword offsets in SPU RAM.
            int start = regs[0xDA2 >> 1] << 2;
            int length = 0x40000 - start;
            int control = regs[0xDAA >> 1];
            bool write = (control & 0x80) != 0;
            int channel = reverbChannel;
            int side = channel << 1;
            int pos = reverbPosition;
            short[] history = reverbHistory;
            history[pos] = history[pos + 64] = (short)Math.Clamp(left, -32768, 32767);
            history[128 + pos] = history[192 + pos] = (short)Math.Clamp(right, -32768, 32767);

            // The PS1 alternates left and right processing at 44.1 kHz.
            // Tap layout corresponds to the existing SPU2 reverb pipeline.
            int mixed = 0;
            if ((regs[0xDAC >> 1] & 0xC) != 0)
            {
                Span<int> addresses = stackalloc int[14];
                Span<int> samples = stackalloc int[14];
                for (int tap = 0; tap < 14; tap++)
                {
                    int reg = tap switch
                    {
                        0 => 0xDE0 + side, 1 or 2 => 0xDD4 + side,
                        3 => 0xDF2 - side, 4 or 5 => 0xDE4 + side,
                        6 => 0xDD8 + side, 7 => 0xDDC + side,
                        8 => 0xDE8 + side, 9 => 0xDEC + side,
                        10 or 11 => 0xDF4 + side, _ => 0xDF8 + side
                    };
                    int displacement = regs[reg >> 1] << 2;
                    if (tap == 2 || tap == 5) displacement--;
                    if (tap == 10 || tap == 12)
                        displacement -= regs[(tap == 10 ? 0xDC0 : 0xDC2) >> 1] << 2;
                    int offset = (reverbOffset + displacement) % length;
                    if (offset < 0) offset += length;
                    int address = start + offset;
                    addresses[tap] = address;
                    samples[tap] = (short)ram[address];
                    if ((control & 0x8040) == 0x8040 && (regs[0xDAE >> 1] & 0x40) == 0 &&
                        (address >> 2) == regs[0xDA4 >> 1])
                    {
                        regs[0xDAE >> 1] |= 0x40;
                        RAM.HW_REGS[0x70 >> 2] |= 0x200;
                    }
                }
                int index = channel * 128 + ((pos - 38) & 63);
                // Symmetric 39-tap FIR: combine mirrored samples and omit
                // exactly-zero odd taps. Preserve the original final rounding.
                long filtered = (long)history[index + 19] * ReverbCoefficients[19];
                for (int tap = 0; tap < 19; tap += 2)
                    filtered += (long)(history[index + tap] + history[index + 38 - tap]) * ReverbCoefficients[tap];
                int input = ((int)Math.Clamp(filtered >> 15, -32768L, 32767L) * (short)regs[(0xDFC + side) >> 1]) >> 15;
                int wall = (short)regs[0xDCE >> 1];
                int iir = (short)regs[0xDC4 >> 1];
                if (write)
                {
                    int same = samples[2] + (int)(((long)(input + ((samples[0] * wall) >> 15) - samples[2]) * iir) >> 15);
                    int diff = samples[5] + (int)(((long)(input + ((samples[3] * wall) >> 15) - samples[5]) * iir) >> 15);
                    ram[addresses[1]] = (ushort)Math.Clamp(same, -32768, 32767);
                    ram[addresses[4]] = (ushort)Math.Clamp(diff, -32768, 32767);
                }
                // Comb taps may alias the reflection destinations. Read them
                // after the reflection writes, in the documented processing order.
                for (int tap = 0; tap < 4; tap++)
                    mixed += ((short)ram[addresses[6 + tap]] * (short)regs[(0xDC6 + tap * 2) >> 1]) >> 15;
                int feedback = (short)ram[addresses[10]];
                int apf1 = (short)regs[0xDD0 >> 1];
                int value = mixed - ((feedback * apf1) >> 15);
                if (write) ram[addresses[11]] = (ushort)Math.Clamp(value, -32768, 32767);
                mixed = feedback + (int)(((long)value * apf1) >> 15);
                feedback = (short)ram[addresses[12]];
                int apf2 = (short)regs[0xDD2 >> 1];
                value = mixed - ((feedback * apf2) >> 15);
                if (write) ram[addresses[13]] = (ushort)Math.Clamp(value, -32768, 32767);
                mixed = feedback + (int)(((long)value * apf2) >> 15);
            }

            int active = 256 + channel * 128;
            int inactive = 256 + (1 - channel) * 128;
            history[active + pos] = history[active + pos + 64] = (short)Math.Clamp(mixed, -32768, 32767);
            history[inactive + pos] = history[inactive + pos + 64] = 0;
            reverbPosition = (pos + 1) & 63;
            reverbChannel ^= 1;
            if (channel != 0) reverbOffset = (reverbOffset + 1) % length;
            int outputIndex = (reverbPosition - 39) & 63;
            int centerCoefficient = ReverbCoefficients[19] * 2;
            long outputLeft = (long)history[256 + outputIndex + 19] * centerCoefficient;
            long outputRight = (long)history[384 + outputIndex + 19] * centerCoefficient;
            for (int tap = 0; tap < 19; tap += 2)
            {
                int coefficient = ReverbCoefficients[tap] * 2;
                outputLeft += (long)(history[256 + outputIndex + tap] + history[256 + outputIndex + 38 - tap]) * coefficient;
                outputRight += (long)(history[384 + outputIndex + tap] + history[384 + outputIndex + 38 - tap]) * coefficient;
            }
            resultLeft = ((int)Math.Clamp(outputLeft >> 15, -32768L, 32767L) * (short)regs[0xD84 >> 1]) >> 15;
            resultRight = ((int)Math.Clamp(outputRight >> 15, -32768L, 32767L) * (short)regs[0xD86 >> 1]) >> 15;
        }
    }
}
