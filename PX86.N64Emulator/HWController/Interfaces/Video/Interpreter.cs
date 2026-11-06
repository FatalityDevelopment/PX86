namespace PX86.N64Emulator.HWController
{
    public sealed partial class VI
    {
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
                long lineDuration = hSync + 1;
                if ((current >> 1) == 1)
                {
                    int leap = (int)((Registers[HSync] >> (16 + (int)(Frames % 5))) & 1);
                    lineDuration = (Registers[Leap] >> (leap * 16)) & 0xfff;
                }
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

                uint interrupt = Registers[Interrupt] & 0x3ff;
                bool coincident;
                if ((lines & 1) != 0 || (interrupt & 1) != 0)
                    coincident = (current >> 1) == (interrupt >> 1);
                else if ((current & 1) != 0)
                    coincident = current + 1 == interrupt;
                else
                    coincident = current == interrupt || (current == lines && interrupt == 0);
                if (coincident)
                    mi.Pending |= MI.VI;
            }
            return videoCycles;
        }

    }
}
