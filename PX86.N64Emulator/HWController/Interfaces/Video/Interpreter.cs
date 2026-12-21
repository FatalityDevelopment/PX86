namespace PX86.N64Emulator.HWController
{
    public sealed partial class VI
    {
        private long LineDuration(uint current, uint hSync)
        {
            if ((current >> 1) != 1)
                return hSync + 1;
            int leap = (int)((Registers[HSync] >> (16 + (int)(Frames % 5))) & 1);
            return (Registers[Leap] >> (leap * 16)) & 0xfff;
        }

        private bool InterruptAt(uint current, uint lines)
        {
            uint interrupt = Registers[Interrupt] & 0x3ff;
            if ((lines & 1) != 0 || (interrupt & 1) != 0)
                return (current >> 1) == (interrupt >> 1);
            if ((current & 1) != 0)
                return current + 1 == interrupt;
            return current == interrupt || (current == lines && interrupt == 0);
        }

        // End the CPU slice at the next retrace or VI interrupt. Otherwise the
        // CPU can run past the edge and change the scanout or service an RCP
        // event before VI has advanced. Use the same fractional clock as RunX.
        internal int LimitCpuSlice(int budget, long videoRemainder)
        {
            uint lines = Registers[VSync] & 0x3ff;
            uint current = Registers[Current];
            uint next = current + 2;
            if (lines == 0 || (next <= lines && !InterruptAt(next, lines)))
                return budget;

            uint hSync = Registers[HSync] & 0xfff;
            if (hSync == 0 || VideoClock <= 0)
                return budget;
            long remaining = LineDuration(current, hSync) - scanlinePhase;
            long numerator = remaining * Program.CPUClockHz - videoRemainder;
            if (numerator > budget * VideoClock)
                return budget;
            return (int)Math.Max(1, (numerator + VideoClock - 1) / VideoClock);
        }

        // Executes scanline timing in the VI's own regional video-clock domain.
        public long RunX(long videoCycles)
        {
            if (videoCycles <= 0)
                return 0;
            uint lines = Registers[VSync] & 0x3ff;
            if (lines == 0)
                return 0;

            uint hSync = Registers[HSync] & 0xfff;
            if (VideoClock <= 0)
            {
                ErrorMessage = "VI video oscillator frequency is invalid.";
                return -2;
            }
            if (hSync == 0)
                return 0;

            scanlinePhase += videoCycles;
            while (true)
            {
                uint current = Registers[Current];
                long lineDuration = LineDuration(current, hSync);
                if (scanlinePhase < lineDuration)
                    break;
                scanlinePhase -= lineDuration;

                // CURRENT counts full scanlines in bits 1..9. Bit 0 identifies
                // the field and changes only at an interlaced field boundary.
                current += 2;
                if (current >= lines + 1)
                {
                    current = (current & 1) ^ ((lines & 1) ^ 1);
                    Frames++;
                }
                Registers[Current] = current;

                if (InterruptAt(current, lines))
                    mi.Pending |= MI.VI;
            }
            return videoCycles;
        }

    }
}
