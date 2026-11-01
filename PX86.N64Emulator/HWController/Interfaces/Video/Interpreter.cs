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

            long halfLinePhase = (long)hSync + 1;
            scanlinePhase += videoCycles * 2;
            while (scanlinePhase >= halfLinePhase)
            {
                scanlinePhase -= halfLinePhase;
                uint current = (Registers[Current] + 1) % (lines + 1);
                Registers[Current] = current;
                if (current == (Registers[Interrupt] & 0x3ff))
                    mi.Pending |= MI.VI;
                if (current == 0)
                    Frames++;
            }
            return videoCycles;
        }

    }
}
