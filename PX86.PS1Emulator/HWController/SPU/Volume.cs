namespace PX86.PS1Emulator.HWController
{
    public sealed unsafe partial class SPU
    {
        private void AdvanceNoise(int control)
        {
            noiseTimer -= 4 + ((control >> 8) & 3);
            if (noiseTimer >= 0) return;
            int feedback = ((noiseLevel >> 15) ^ (noiseLevel >> 12) ^
                (noiseLevel >> 11) ^ (noiseLevel >> 10) ^ 1) & 1;
            noiseLevel = (ushort)((noiseLevel << 1) | feedback);
            int period = 0x20000 >> ((control >> 10) & 15);
            noiseTimer += period;
            if (noiseTimer < 0) noiseTimer += period;
        }

        private static int AdvanceVolume(ushort setting, ushort* current, ref int counter)
        {
            if ((setting & 0x8000) == 0)
            {
                *current = (ushort)(setting << 1);
                counter = 0;
                return (short)*current;
            }

            int level = (short)*current;
            int rate = setting & 0x7F;
            if (rate == 0x7F) return level;
            bool exponential = (setting & 0x4000) != 0;
            bool decreasing = (setting & 0x2000) != 0;
            // Exponential decrease ignores the phase-inversion bit.
            bool negative = (setting & 0x1000) != 0 && !(exponential && decreasing);
            int shift = rate >> 2;
            int step = 7 - (rate & 3);
            if (decreasing ^ negative) step = ~step;
            step <<= Math.Max(0, 11 - shift);
            int increment = 0x8000 >> Math.Max(0, shift - 11);
            if (exponential && decreasing)
                step = (step * level) >> 15;
            else if (exponential && level > 0x6000)
            {
                if (shift < 10) step >>= 2;
                else if (shift == 10) { step >>= 1; increment >>= 1; }
                else increment >>= 2;
            }
            counter += Math.Max(1, increment);
            if (counter < 0x8000) return level;
            counter = 0;
            level += step;
            level = decreasing ? (negative ? Math.Clamp(level, -0x8000, 0) : Math.Clamp(level, 0, 0x7FFF))
                : Math.Clamp(level, -0x8000, 0x7FFF);
            *current = (ushort)level;
            return level;
        }
    }
}
