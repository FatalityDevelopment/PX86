namespace PX86.N64Emulator.HWController
{
    // Audio Interface register and two-entry DMA FIFO timing.
    // Sample delivery to the platform audio backend is a separate output path.
    public sealed partial class AI
    {
        private readonly MI mi;
        private readonly VI vi;
        private uint dramAddress;
        private uint control;
        private uint dacRate;
        private uint bitRate;
        private uint activeLength;
        private uint activeAddress;
        private uint activeSamplesOutput;
        public Action<short, short>? Output;
        public int SampleRate() => dacRate == 0 ? 0 : (int)(vi.VideoClock / (dacRate + 1));
        private uint queuedLength;
        private uint queuedAddress;
        private long activeCycles;
        // The active buffer's whole duration, fixed when it started: DAC_RATE may change
        // while it plays, so progress is measured against this, never a re-derived length.
        private long activeDuration;
        private long queuedCycles;
        private uint status;
        public bool Running() => (status & 0x40000000) != 0;
        public string ErrorMessage = string.Empty;

        public AI(MI interrupts, VI video)
        {
            mi = interrupts;
            vi = video;
        }

        public void Reset()
        {
            dramAddress = control = dacRate = bitRate = 0;
            activeLength = queuedLength = queuedAddress = 0;
            activeAddress = activeSamplesOutput = 0;
            activeCycles = queuedCycles = activeDuration = 0;
            status = 0;
            ErrorMessage = string.Empty;
            mi.Pending &= ~MI.AI;
        }

        public uint Read(uint address)
        {
            return (address & 0xffff) switch
            {
                // On the RCP, reads of the write-only AI registers mirror AI_LEN.
                0x00 => RemainingLength(),
                0x04 => RemainingLength(),
                0x08 => RemainingLength(),
                0x0c => status | 0x01100000u | (control << 25) | ((status >> 31) & 1),
                0x10 => RemainingLength(),
                0x14 => RemainingLength(),
                _ => 0
            };
        }

        public void Write(uint address, uint value)
        {
            switch (address & 0xffff)
            {
                case 0x00:
                    if ((status & 0x80000000) == 0)
                        dramAddress = value & 0x00fffff8;
                    break;
                case 0x04:
                {
                    uint length = value & 0x3fff8;
                    if (length == 0)
                        break;
                    long duration = Duration(length);
                    if ((status & 0x40000000) == 0)
                    {
                        activeLength = length;
                        activeAddress = dramAddress;
                        activeSamplesOutput = 0;
                        activeCycles = duration;
                        activeDuration = duration;
                        status |= 0x40000000;
                    }
                    else if ((status & 0x80000000) == 0)
                    {
                        queuedAddress = dramAddress;
                        queuedLength = length;
                        queuedCycles = duration;
                        status |= 0x80000000;
                    }
                    break;
                }
                case 0x08:
                    control = value & 1;
                    break;
                case 0x0c:
                    mi.Pending &= ~MI.AI;
                    break;
                case 0x10:
                    dacRate = value & 0x3fff;
                    break;
                case 0x14:
                    bitRate = value & 0xf;
                    break;
            }
        }

        private long Duration(uint length)
        {
            // One stereo sample consumes (DAC_RATE + 1) source-clock ticks.
            return Math.Max(1, ((long)length / 4) * (dacRate + 1));
        }

        private uint RemainingLength()
        {
            if (activeLength == 0 || activeCycles <= 0)
                return 0;
            return (uint)Math.Min(activeLength, ((long)activeLength * activeCycles / activeDuration + 7) & ~7L);
        }


    }
}
