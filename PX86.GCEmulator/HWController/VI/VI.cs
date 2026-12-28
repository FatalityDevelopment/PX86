using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static partial class VI
    {
        public static ulong HalfLineCycles;
        public static uint HalfLine;
        public static ulong Fields;
        public static Action? FrameReady;
        public static void Reset()
        {
            Array.Clear(RAM.HW_REGS, BASE, 0x78 / 4);
            HalfLineCycles = 0;
            HalfLine = 0;
            Fields = 0;
            RAM.HW_REGS[BEAM] = 0x00010001;
            PI.ClearInterrupt(PI.IRQ.VI);
        }

        public static void WriteControl(ushort value)
        {
            RAM.HW_REGS[VERTICAL] = (RAM.HW_REGS[VERTICAL] & 0xFFFF0000) | (uint)(value & 0x03FD);
            if ((value & 2) != 0)
            {
                HalfLine = 0;
                HalfLineCycles = 0;
                RAM.HW_REGS[BEAM] = 0x00010001;
                for (int i = 0; i < 4; i++)
                    RAM.HW_REGS[INTERRUPT0 + i] &= 0x7FFFFFFF;
                PI.ClearInterrupt(PI.IRQ.VI);
            }
        }

        public static void WriteInterrupt(int index, uint value)
        {
            // Unlike DI/EXI, VI pending status is cleared by writing zero.
            RAM.HW_REGS[INTERRUPT0 + index] =
                (RAM.HW_REGS[INTERRUPT0 + index] & value & 0x80000000) | (value & 0x17FF07FF);
            bool pending = false;
            for (int i = 0; i < 4; i++)
                pending |= (RAM.HW_REGS[INTERRUPT0 + i] & 0x90000000) == 0x90000000;
            if (pending) PI.SetInterrupt(PI.IRQ.VI);
            else PI.ClearInterrupt(PI.IRQ.VI);
        }

        public static void Advance(ulong cycles)
        {
            uint vertical = RAM.HW_REGS[VERTICAL];
            if ((vertical & 1) == 0)
                return;
            uint halfWidth = RAM.HW_REGS[HORIZONTAL0] & 0x3FF;
            uint equalization = (vertical >> 16) & 15;
            uint active = (vertical >> 20) & 0x3FF;
            uint odd = RAM.HW_REGS[BLANK_ODD];
            uint even = RAM.HW_REGS[BLANK_EVEN];
            uint oddLines = equalization * 3 + active * 2 + (odd & 0x3FF) + ((odd >> 16) & 0x3FF);
            uint evenLines = equalization * 3 + active * 2 + (even & 0x3FF) + ((even >> 16) & 0x3FF);
            uint frameLines = (vertical & 4) != 0 ? oddLines : oddLines + evenLines;
            if (halfWidth == 0 || oddLines == 0 || frameLines == 0)
                return;
            uint sampleCycles = (RAM.HW_REGS[CLOCK] & 0x00010000) != 0 ? 18u : 36u;
            ulong halfCycles = (ulong)halfWidth * sampleCycles;
            // Programming timing mid-field can shorten a half-line/frame.
            if (HalfLineCycles >= halfCycles) HalfLineCycles %= halfCycles;
            if (HalfLine >= frameLines) HalfLine %= frameLines;
            bool pending = false;
            while (cycles != 0)
            {
                ulong step = Math.Min(cycles, halfCycles - HalfLineCycles);
                ulong end = HalfLineCycles + step;
                for (int i = 0; i < 4; i++)
                {
                    ref uint interrupt = ref RAM.HW_REGS[INTERRUPT0 + i];
                    uint h = interrupt & 0x7FF;
                    uint v = (interrupt >> 16) & 0x7FF;
                    if (h != 0 && v != 0)
                    {
                        uint line = 0, dot = h - 1;
                        if (dot >= halfWidth) (line, dot) = Math.DivRem(dot, halfWidth);
                        uint targetLine = (v - 1) * 2 + line;
                        ulong targetCycle = (ulong)dot * sampleCycles;
                        if (targetLine == HalfLine && targetCycle >= HalfLineCycles && targetCycle < end)
                            interrupt |= 0x80000000;
                    }
                    pending |= (interrupt & 0x90000000) == 0x90000000;
                }
                HalfLineCycles = end;
                cycles -= step;
                if (HalfLineCycles == halfCycles)
                {
                    HalfLineCycles = 0;
                    HalfLine++;
                    if (HalfLine == oddLines || HalfLine == frameLines)
                    {
                        Fields++;
                        FrameReady?.Invoke();
                    }
                    if (HalfLine == frameLines) HalfLine = 0;
                }
            }
            uint horizontal = (uint)HalfLineCycles / sampleCycles + (HalfLine & 1) * halfWidth + 1;
            RAM.HW_REGS[BEAM] = ((HalfLine / 2 + 1) << 16) | horizontal;
            if (pending) PI.SetInterrupt(PI.IRQ.VI);
            else PI.ClearInterrupt(PI.IRQ.VI);
        }
    }
}
