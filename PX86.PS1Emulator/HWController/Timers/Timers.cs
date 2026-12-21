using PX86.PS1Emulator.Memory;

namespace PX86.PS1Emulator.HWController
{
    // Three 16-bit root counters. The PS2 IOP's additional three counters and
    // COUNT coupling do not exist in the PlayStation.
    public sealed unsafe partial class Timers
    {
        private readonly GPU gpu;
        public Timers(GPU gpu)
        {
            this.gpu = gpu;
        }
        private readonly uint[] divider = new uint[3];
        private readonly bool[] irqIssued = new bool[3];
        private readonly bool[] blank = new bool[2];
        private readonly bool[] syncReleased = new bool[2];
        public string LastError = string.Empty;
        internal ulong Timer2Interrupts;

        public void Reset()
        {
            Timer2Interrupts = 0;
            Array.Clear(divider);
            Array.Clear(irqIssued);
            Array.Clear(syncReleased);
            blank[0] = gpu.InHBlank;
            blank[1] = gpu.InVBlank;
            LastError = string.Empty;
            for (int i = 0; i < 3; i++)
            {
                int reg = 0x40 + i * 4;
                RAM.HW_REGS[reg] = RAM.HW_REGS[reg + 2] = 0;
                RAM.HW_REGS[reg + 1] = 0x400;
            }
        }

        public uint Read(uint offset)
        {
            ref uint reg = ref RAM.HW_REGS[offset >> 2];
            uint value = reg;
            if ((offset & 15) == 4)
                reg &= ~0x1800u;
            return value;
        }

        public void Write(uint offset, uint value, uint mask)
        {
            int timer = (int)((offset - 0x100) >> 4);
            ref uint reg = ref RAM.HW_REGS[offset >> 2];
            value = (reg & ~mask) | (value & mask);
            reg = (value & 0x3FF) | 0x400;
            RAM.HW_REGS[0x40 + timer * 4] = 0;
            divider[timer] = 0;
            irqIssued[timer] = false;
            if (timer < 2)
            {
                syncReleased[timer] = false;
                blank[timer] = timer == 0 ? gpu.InHBlank : gpu.InVBlank;
            }
        }

        public int Advance(long cycles)
        {
            for (int timer = 0; timer < 3; timer++)
            {
                int idx = 0x40 + timer * 4;
                ref uint count = ref RAM.HW_REGS[idx];
                ref uint mode = ref RAM.HW_REGS[idx + 1];
                uint target = RAM.HW_REGS[idx + 2];
                uint source = (mode >> 8) & 3;
                uint syncMode = (mode >> 1) & 3;
                bool synchronized = (mode & 1) != 0;

                if (timer == 2 && synchronized && syncMode is 0 or 3)
                    continue;

                int segments = timer == 2 ? 1 : gpu.TimerClockCount;
                for (int segment = 0; segment < segments; segment++)
                {
                    uint ticks;
                    if (timer == 2)
                    {
                        ticks = (uint)cycles;
                        if ((source & 2) != 0)
                        {
                            ticks += divider[timer];
                            divider[timer] = ticks & 7;
                            ticks >>= 3;
                        }
                    }
                    else
                    {
                        ref GPU.TimerClock clock = ref gpu.TimerClocks[segment];
                        bool inBlank = timer == 0 ? clock.HBlank : clock.VBlank;
                        bool enteringBlank = inBlank && !blank[timer];
                        blank[timer] = inBlank;

                        if (synchronized)
                        {
                            switch (syncMode)
                            {
                                case 0:
                                    if (inBlank)
                                        continue;
                                    break;
                                case 1:
                                    if (enteringBlank)
                                        count = 0;
                                    break;
                                case 2:
                                    if (enteringBlank)
                                        count = 0;
                                    if (!inBlank)
                                        continue;
                                    break;
                                case 3:
                                    if (enteringBlank)
                                        syncReleased[timer] = true;
                                    if (!syncReleased[timer])
                                        continue;
                                    break;
                            }
                        }

                        ticks = (source & 1) == 0 ? clock.SystemClocks : timer == 0 ? clock.DotClocks : clock.HBlanks;
                    }

                    while (ticks != 0)
                    {
                        uint toOverflow = 0x10000u - count;
                        uint toTarget = target > count ? target - count : toOverflow + target;
                        uint step = Math.Min(ticks, Math.Min(toOverflow, toTarget));
                        count = (count + step) & 0xFFFF;
                        ticks -= step;
                        bool overflow = step == toOverflow;
                        bool reached = step == toTarget || (overflow && target == 0);
                        if (reached)
                            mode |= 0x800;
                        if (overflow)
                            mode |= 0x1000;
                        if (reached && (mode & 8) != 0)
                            count = 0;
                        if ((!reached || (mode & 0x10) == 0) && (!overflow || (mode & 0x20) == 0))
                            continue;
                        if (irqIssued[timer] && (mode & 0x40) == 0)
                            continue;
                        irqIssued[timer] = true;
                        if ((mode & 0x80) != 0)
                        {
                            mode ^= 0x400;
                            if ((mode & 0x400) != 0)
                                continue;
                        }
                        RAM.HW_REGS[0x70 >> 2] |= 1u << (4 + timer);
                        if (timer == 2 && SystemMetrics.Enabled)
                            Timer2Interrupts++;
                    }
                }
            }
            return 0;
        }
    }
}
